using System;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Communications;
using EFT.UI;
using EFT.UI.BattleTimer;
using HarmonyLib;
using Newtonsoft.Json;
using SPT.Common.Http;
using UnityEngine;

namespace ModernTarkov.Compatibility
{
    internal sealed class EmergencyExtract
    {
        private static readonly Version MinimumVersion = new Version(2, 2, 6);
        private static readonly Version MaximumVersion = MinimumVersion;
        private static EmergencyExtract instance;
        private readonly ExtractionApi api;
        private readonly ManualLogSource log;
        private readonly ConfigEntry<KeyboardShortcut> shortcut;
        private readonly UnstuckSearch search = new UnstuckSearch();
        private const double CountdownSeconds = 60;
        private const double SettlementDelay = 4.25;
        private const float RecoveryDistance = 0.20f;
        private AbstractGame raid;
        private Player trackedPlayer;
        private object connection;
        private string host;
        private Guid raidId;
        private bool publish;
        private Task<int> pending;
        private double requested, refresh, expires;
        private bool canConfirmExtraction;
        private Vector3 stuckPosition;
        private double countdownUntil, settleAfter;
        private CustomTimerPanel timerRow;
        private int displayedSeconds;

        private EmergencyExtract(ExtractionApi api, ConfigFile config, ManualLogSource log)
        {
            this.api = api;
            this.log = log;
            shortcut = config.Bind("Emergency Extraction", "Shortcut", new KeyboardShortcut(KeyCode.F9),
                "Search for a safe position. Press again after a failed search for a 60-second extraction.");
        }

        private static bool Supported(Version value, Version minimum, Version maximum) =>
            value >= minimum && (maximum == null || value <= maximum);

        internal static void Install(ConfigFile config, ManualLogSource logger)
        {
            if (!Chainloader.PluginInfos.TryGetValue(FikaPresence.Id, out var plugin)) return;
            var version = plugin.Metadata.Version;
            if (!Supported(version, MinimumVersion, MaximumVersion))
            {
                logger.LogInfo($"Skipping emergency extraction for unsupported Fika {version}.");
                return;
            }

            var harmony = new Harmony(Plugin.PluginId + ".emergency-extract");
            try
            {
                var api = new ExtractionApi(plugin.Instance.GetType().Assembly);
                var feature = new EmergencyExtract(api, config, logger);
                harmony.Patch(api.CameraUpdate, prefix: new HarmonyMethod(typeof(EmergencyExtract), nameof(AllowCamera)));
                instance = feature;
                ClientVersionPatch.Register(Feature.EmergencyExtract);
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                logger.LogWarning($"Skipping emergency extraction for Fika {version}: {error}");
            }
        }

        private static bool AllowCamera() => instance == null || !instance.shortcut.Value.IsDown() ||
            !instance.Authorized() || !instance.api.CameraPressed() || !instance.TryGetLocalPlayer(out _);

        internal static void Tick()
        {
            try { instance?.Update(); }
            catch (Exception error)
            {
                instance.ResetExtraction();
                instance.log.LogError($"Emergency extraction disabled: {error}");
                instance = null;
            }
        }

        private bool Authorized() => connection != null && expires > Time.realtimeSinceStartupAsDouble &&
            ReferenceEquals(connection, ClientVersionPatch.ConnectionFor(Feature.EmergencyExtract)) &&
            ReferenceEquals(raid, Singleton<AbstractGame>.Instance) && raidId == api.Raid() && host == api.Group();

        private static async Task<int> Request(string host, Guid raid, bool publish)
        {
            try
            {
                var body = JsonConvert.SerializeObject(new { Version = VersionProtocol.Current, Host = host,
                    Raid = raid, Publish = publish });
                var result = await RequestHandler.PostJsonAsync(VersionProtocol.ExtractionPath, body).ConfigureAwait(false);
                return int.TryParse(result, out int seconds) && seconds > 0 && seconds <= 45 ? seconds : 0;
            }
            catch (Exception) { return 0; } // No authorization on transport failure.
        }

        private void Update()
        {
            var active = ClientVersionPatch.ConnectionFor(Feature.EmergencyExtract);
            var game = active == null ? null : Singleton<AbstractGame>.Instance;
            if (!api.Game.IsInstanceOfType(game) || game.Status != GameStatus.Started)
            {
                if (raid != null) Clear();
                return;
            }

            var controller = api.Controller.Invoke(game, null);
            var group = api.Group();
            var id = api.Raid();
            if (controller == null || string.IsNullOrEmpty(group) || id == Guid.Empty)
            {
                Clear();
                return;
            }

            bool isHost = (bool)api.IsServer.Invoke(controller, null);
            if (!ReferenceEquals(raid, game) || !ReferenceEquals(connection, active) ||
                id != raidId || host != group || publish != isHost)
            {
                Clear();
                connection = active;
                raid = game;
                host = group;
                raidId = id;
                publish = isHost;
            }

            double now = Time.realtimeSinceStartupAsDouble;
            if (now >= expires && (canConfirmExtraction || countdownUntil > 0)) ResetExtraction();
            if (pending != null && pending.IsCompleted)
            {
                expires = requested + pending.Result;
                pending = null;
                refresh = expires > now ? Math.Max(now + 1, Math.Min(requested + 15, expires - 3)) : now + 5;
            }
            if (pending == null && now >= refresh)
            {
                requested = now;
                pending = Request(host, raidId, publish);
            }

            var currentPlayer = Singleton<GameWorld>.Instance?.MainPlayer;
            if (!ReferenceEquals(trackedPlayer, currentPlayer))
            {
                ResetExtraction();
                settleAfter = 0;
                trackedPlayer = currentPlayer;
            }
            if (!api.Player.IsInstanceOfType(trackedPlayer)) return;
            // An already completed extraction must still settle if the lease expires.
            if (settleAfter > 0)
            {
                FinishWhenReady(now, controller);
                return;
            }
            if (now >= expires)
            {
                if (canConfirmExtraction || countdownUntil > 0) ResetExtraction();
                return;
            }
            bool shortcutPressed = shortcut.Value.IsDown();
            if (!canConfirmExtraction && countdownUntil == 0 && !shortcutPressed) return;
            if (raid.Status != GameStatus.Started || trackedPlayer.MovementContext == null ||
                trackedPlayer.HealthController?.IsAlive != true ||
                api.HasExtracted(raid, trackedPlayer))
            {
                ResetExtraction();
                return;
            }

            if ((canConfirmExtraction || countdownUntil > 0) &&
                (trackedPlayer.MovementContext.TransformPosition - stuckPosition).sqrMagnitude >= RecoveryDistance * RecoveryDistance)
            {
                if (countdownUntil > 0)
                    Warn("角色已移动，紧急撤离已取消。");
                ResetExtraction();
            }

            if (countdownUntil > 0)
            {
                if (timerRow == null || !Authorized()) ResetExtraction();
                else if (shortcutPressed)
                {
                    ResetExtraction();
                    Warn("紧急撤离已取消。");
                }
                else if (now >= countdownUntil && TryGetLocalPlayer(out var countdownPlayer))
                {
                    ResetExtraction();
                    ExtractIfStillStuck(countdownPlayer, now);
                }
                else UpdateTimer(now);

                return;
            }

            if (!shortcutPressed || !TryGetLocalPlayer(out var player))
                return;

            bool confirmed = canConfirmExtraction;
            canConfirmExtraction = false;

            try
            {
                switch (search.FindFor(player, out var destination))
                {
                    case UnstuckSearch.Result.Unavailable:
                        Warn("当前无法检查角色碰撞，请稍后再试。");
                        break;
                    case UnstuckSearch.Result.CurrentPositionUsable:
                        Warn("当前位置至少有一个方向可通行，未传送。");
                        break;
                    case UnstuckSearch.Result.NoDestination:
                        stuckPosition = player.MovementContext.TransformPosition;
                        if (!confirmed)
                        {
                            canConfirmExtraction = true;
                            Warn($"附近找不到安全落点。再次按 {shortcut.Value}，可开始 60 秒紧急撤离倒计时。");
                        }
                        else if (HasTime(CountdownSeconds))
                        {
                            if (!StartTimer(now))
                            {
                                Warn("撤离计时面板尚未就绪，请稍后再试。");
                                break;
                            }
                            Warn($"60 秒后紧急撤离。再次按 {shortcut.Value} 可取消。");
                        }
                        else
                        {
                            Warn("剩余战局时间不足 60 秒，无法启动紧急撤离。");
                        }
                        break;
                    case UnstuckSearch.Result.Found:
                        player.Teleport(destination, false);
                        Warn("已传送到附近可站立的位置。");
                        break;
                }
            }
            catch (Exception exception)
            {
                log.LogError(exception);
                Warn("脱困检查未完成，请查看 BepInEx 日志。");
            }
        }

        private void ExtractIfStillStuck(Player player, double now)
        {
            try
            {
                if (!HasTime(0) || search.FindFor(player, out _) != UnstuckSearch.Result.NoDestination)
                {
                    Warn("紧急撤离已取消，地形或战局状态已变化。");
                    return;
                }

                api.SetLocation.Invoke(raid, new object[] { string.Empty });
                api.Extract.Invoke(raid, new object[] { player, null, null });
                settleAfter = now + SettlementDelay;
            }
            catch (Exception exception)
            {
                log.LogError(exception);
                Warn("紧急撤离未完成，请查看 BepInEx 日志。");
            }
        }

        private void Clear()
        {
            raid = null;
            trackedPlayer = null;
            connection = null;
            pending = null;
            expires = refresh = settleAfter = 0;
            ResetExtraction();
        }

        private void FinishWhenReady(double now, object controller)
        {
            if (now < settleAfter || !api.CanStop(controller)) return;
            settleAfter = 0;
            try
            {
                api.Stop.Invoke(raid, new[] { trackedPlayer.ProfileId, api.ExitStatus.Invoke(raid, null),
                    api.ExitLocation.Invoke(raid, null), 0f });
            }
            catch (Exception exception)
            {
                log.LogError(exception);
                Warn("撤离结算未完成，请查看 BepInEx 日志。");
            }
        }

        private bool HasTime(double seconds)
        {
            var timer = raid.GameTimer;
            return timer != null && timer.SessionTime is TimeSpan duration &&
                (duration - timer.PastTime).TotalSeconds > seconds;
        }

        private void ResetExtraction()
        {
            canConfirmExtraction = false;
            countdownUntil = 0;
            if (timerRow != null)
            {
                timerRow.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(timerRow.gameObject);
            }
            timerRow = null;
        }

        private bool StartTimer(double now)
        {
            var ui = MonoBehaviourSingleton<GameUI>.Instance;
            var panel = ui == null ? null : ui.TimerPanel;
            if (panel == null) return false;

            // Use the persistent timer area, independent of the collapsible exit list and event timer.
            var fields = Traverse.Create(panel);
            var template = fields.Field("_eventTimerTemplate").GetValue<CustomTimerPanel>();
            var parent = fields.Field("_mainContainer").GetValue<RectTransform>();
            var list = fields.Field("_timersPanel").GetValue<RectTransform>();
            if (template == null || parent == null || list == null) return false;

            try
            {
                timerRow = UnityEngine.Object.Instantiate(template, parent);
                var rect = (RectTransform)timerRow.transform;
                rect.SetSiblingIndex(0);
                if (list.rect.width > 0) rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, list.rect.width);
                // Drive the native formatter from the same real-time deadline as extraction.
                timerRow.enabled = false;
                timerRow.Show(EFTDateTimeClass.UtcNow.AddSeconds(CountdownSeconds), new System.Text.StringBuilder(8));
                timerRow.SetTimerCaption("紧急撤离");
                countdownUntil = now + CountdownSeconds;
                displayedSeconds = -1;
                UpdateTimer(now);
                return true;
            }
            catch
            {
                ResetExtraction();
                throw;
            }
        }

        private void UpdateTimer(double now)
        {
            int seconds = Math.Max(0, (int)Math.Ceiling(countdownUntil - now));
            if (seconds == displayedSeconds) return;
            timerRow.SetTimerText(TimeSpan.FromSeconds(seconds));
            displayedSeconds = seconds;
        }

        private bool TryGetLocalPlayer(out Player player)
        {
            player = null;
            if (!Application.isFocused || Cursor.lockState != CursorLockMode.Locked ||
                !Authorized() || raid.Status != GameStatus.Started ||
                api.Spectator())
                return false;

            var console = MonoBehaviourSingleton<PreloaderUI>.Instance?.Console;
            if (console != null && console.IsConsoleVisible)
                return false;

            player = Singleton<GameWorld>.Instance?.MainPlayer;
            if (!api.Player.IsInstanceOfType(player) || !ReferenceEquals(trackedPlayer, player) ||
                !player.IsYourPlayer || player.HealthController?.IsAlive != true ||
                api.HasExtracted(raid, player) || player.PointOfView != EPointOfView.FirstPerson ||
                player.MovementContext == null || player.CharacterController?.isEnabled != true)
                return false;

            switch (player.CurrentStateName)
            {
                case EPlayerState.Idle:
                case EPlayerState.Run:
                case EPlayerState.Sprint:
                case EPlayerState.ProneIdle:
                case EPlayerState.ProneMove:
                    return true;
                default:
                    return false;
            }
        }

        private static void Warn(string message)
        {
            NotificationManagerClass.DisplayWarningNotification(message, ENotificationDurationType.Long);
        }
    }
}
