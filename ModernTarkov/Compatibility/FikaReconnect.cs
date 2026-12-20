#if !SPT41
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.UI;
using HarmonyLib;
using JsonType;
using Newtonsoft.Json;
using SPT.Common.Http;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace ModernTarkov.Compatibility
{
    internal sealed partial class FikaReconnect
    {
        private static readonly Version MinimumVersion = new Version(2, 2, 6);
        private static readonly Version MaximumVersion = MinimumVersion;
        private bool manualOnly;
        private static FikaReconnect current;
        private readonly ManualLogSource log;
        private readonly FikaReconnectApi api;
        private readonly bool auto, persist, warnHost;
        private readonly int refresh;
        private string profile, file;
        private DefaultUIButton play, button;
        private MonoBehaviour browserList;
        private Record saved;
        private Room available, opening;
        private object client;
        private int generation;
        private bool interrupted, joining, selecting, active, cancelled, discover;
        private Guid terminal;
        private double next, expires;
        private Task<Room> lookup;
        private int queryGeneration;
        private BaseLocalGame<EftGamePlayerOwner> interruptedGame;
        private static double Now => Time.realtimeSinceStartupAsDouble;

        internal class Record
        {
            public string Host;
            public Guid Raid;
        }

        internal sealed class Room : Record
        {
            public bool Started;
            public string Location;
            public ESideType Side;
            public EDateTime Time;
        }

        private FikaReconnect(FikaReconnectApi api, ConfigFile config, ManualLogSource logger)
        {
            this.api = api;
            log = logger;
            auto = config.Bind("Fika.Reconnect", "AutoReconnect", true,
                "Retry after a network timeout when the main menu becomes available.").Value;
            persist = config.Bind("Fika.Reconnect", "PersistReconnectRecord", true,
                "Keep the room identifiers across game restarts.").Value;
            warnHost = config.Bind("Fika.Reconnect", "WarnHostBeforeClosing", true,
                "Notify the host when a player is still restoring the connection.").Value;
            refresh = config.Bind("Fika.Reconnect", "StatusRefreshSeconds", 15,
                new ConfigDescription("Seconds between checks for a pending raid in the main menu.",
                    new AcceptableValueRange<int>(5, 300))).Value;
        }

        private static bool Supported(Version value, Version minimum, Version maximum) =>
            value >= minimum && (maximum == null || value <= maximum);

        internal static void Install(ConfigFile config, ManualLogSource logger)
        {
            if (!Chainloader.PluginInfos.TryGetValue(FikaPresence.Id, out var plugin) ||
                !config.Bind("Fika.Reconnect", "Enabled", true, "Offer recovery for interrupted Fika raids.").Value) return;
            var version = plugin.Metadata.Version;
            if (!Supported(version, MinimumVersion, MaximumVersion))
            {
                logger.LogInfo($"Skipping reconnect menu for unsupported Fika {version}.");
                return;
            }
            var harmony = new Harmony(Plugin.PluginId + ".fika-reconnect-menu");
            try
            {
                var a = new FikaReconnectApi(plugin.Instance.GetType().Assembly);
                if (a.Headless()) return;
                current = new FikaReconnect(a, config, logger);
                HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(FikaReconnect), name);
                harmony.Patch(a.Menu, postfix: Hook(nameof(MenuShown)));
                harmony.Patch(a.SelectSide, prefix: Hook(nameof(Select)));
                harmony.Patch(a.BrowserStart, postfix: Hook(nameof(BrowserReady)));
                harmony.Patch(a.Refresh, postfix: Hook(nameof(Refreshed)));
                harmony.Patch(a.JoinMethod, prefix: Hook(nameof(JoiningFromList)));
                harmony.Patch(a.Init, prefix: Hook(nameof(JoiningRaid)));
                harmony.Patch(a.Drop, prefix: Hook(nameof(Dropped)));
                harmony.Patch(a.Death, postfix: Hook(nameof(Died)));
                harmony.Patch(a.Extract, postfix: Hook(nameof(Extracted)));
                harmony.Patch(a.Leave, prefix: Hook(nameof(Ended)));
                harmony.Patch(a.Stop, prefix: Hook(nameof(Ended)));
                logger.LogInfo($"Fika {version} reconnect menu installed.");
                InstallLoadingChecks(plugin.Instance.GetType().Assembly, version, logger);
            }
            catch (Exception e)
            {
                current = null;
                harmony.UnpatchSelf();
                logger.LogWarning($"Skipping reconnect menu for Fika {version}: {e.GetBaseException().Message}");
            }
        }

        private static string CacheKey(string backend, string id)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(backend + "\n" + id))).Replace("-", "");
        }

        private void SetProfile(string id)
        {
            var path = Path.Combine(BepInEx.Paths.BepInExRootPath, "cache", "ModernTarkov", "Reconnect",
                CacheKey(RequestHandler.Host, id) + ".json");
            if (profile == id && file == path) return;
            generation++;
            profile = id;
            file = path;
            saved = null;
            interrupted = active = false;
            discover = true;
            terminal = Guid.Empty;
            client = null;
            try
            {
                if (!persist || !File.Exists(file)) return;
                var entry = JsonConvert.DeserializeObject<Record>(File.ReadAllText(file));
                if (entry != null && !string.IsNullOrEmpty(entry.Host) && entry.Raid != Guid.Empty)
                    saved = entry;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is JsonException)
            {
                log.LogWarning($"Ignoring unreadable Fika recovery record: {e.Message}");
            }
        }

        private void Save(Record record)
        {
            saved = record;
            try
            {
                if (record == null || !persist)
                {
                    if (file != null && File.Exists(file)) File.Delete(file);
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                var tmp = file + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(new Record { Host = record.Host, Raid = record.Raid }));
                if (File.Exists(file)) File.Replace(tmp, file, null);
                else File.Move(tmp, file);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                log.LogWarning($"Fika recovery cache update failed: {e.Message}");
            }
        }

        private static void JoiningRaid(object __instance)
        {
            var r = current;
            if (r == null || !r.api.Client() || r.api.Spectator() || r.api.Headless()) return;
            var id = r.api.ProfileOfClient()?.ProfileId;
            var host = r.api.Group();
            var raid = r.api.GuidOfRaid();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(host) || raid == Guid.Empty || id == host) return;
            r.SetProfile(id);
            r.generation++;
            r.active = true;
            r.manualOnly = false;
            r.transportLost = false;
            r.discover = false;
            r.interrupted = false;
            r.client = __instance;
            r.available = r.opening = null;
            r.Save(new Record { Host = host, Raid = raid });
        }

        private static void Died(Player __instance)
        {
            if (__instance.IsYourPlayer) Ended();
        }

        private static void Extracted(Player __0)
        {
            if (__0 != null && __0.IsYourPlayer) Ended();
        }

        private static void Ended()
        {
            var r = current;
            if (r == null || !r.active) return;
            FikaStartupDisconnect.EndFast();
            r.generation++;
            r.active = r.interrupted = false;
            r.transportLost = false;
            r.client = null;
            r.interruptedGame = null;
            r.terminal = r.saved?.Raid ?? Guid.Empty;
            r.discover = false;
            r.Save(null);
        }

        private static void Dropped(object __instance, object __0, object __1)
        {
            var r = current;
            if (r == null || !r.active || !ReferenceEquals(r.client, __instance) ||
                r.api.Transit()) return;
            r.log.LogInfo($"Fika transport disconnect reason={r.api.Reason.GetValue(__1)}, fastArmed={FikaStartupDisconnect.IsFastPeer(__0)}.");
            if (!r.api.TimedOut(__1))
            {
                // A socket failure can destroy this peer before the first Echo.
                // It cannot be resumed in place, but it still needs menu recovery.
                if (!FikaStartupDisconnect.IsRecoveryPeer(__0)) return;
                if (r.api.RemoteClosed(__1)) StopRetries();
                else if (!r.api.TransportGone(__1)) return;
            }
            RecoverLocally();
        }

        internal static void RecoverLocally()
        {
            var r = current;
            if (r == null || !r.active || r.transportLost) return;
            r.interrupted = !r.manualOnly;
            FikaStartupDisconnect.EndFast();
            r.transportLost = true;
            r.client = null;
            var game = Singleton<AbstractGame>.Instance as BaseLocalGame<EftGamePlayerOwner>;
            if (game != null && game.GetType() == r.api.Stop.DeclaringType && game.Status == GameStatus.Started)
                r.interruptedGame = game;
            r.log.LogInfo("Fika transport stopped. Rechecking the room from the menu.");
        }

        // Run outside LiteNetLib's PollEvents. A transport failure is not an
        // extraction: Stop/StopFromCancel both submit a raid result or leave.
        private void ReturnFromInterruptedRaid()
        {
            var game = interruptedGame;
            interruptedGame = null;
            if (!active || !transportLost || game == null || !ReferenceEquals(game, Singleton<AbstractGame>.Instance)
                || game.Status != GameStatus.Started || api.Transit()) return;
            var player = Singleton<GameWorld>.Instance?.MainPlayer;
            if (player == null || player.HealthController?.IsAlive != true) return;
            var callback = (Callback<ExitStatus, TimeSpan, MetricsClass>)api.Callback.GetValue(game);
            if (callback == null) return;
            game.Status = GameStatus.Stopping;
            game.GameTimer?.TryStop();
            CurrentScreenSingletonClass.Instance?.CloseAllScreensForced();
            game.CleanUp();
            game.Status = GameStatus.Stopped;
            callback(new Result<ExitStatus, TimeSpan, MetricsClass> { Error = "Fika connection timed out" });
            UIEventSystem.Instance?.Enable();
        }

        private static void MenuShown(MenuScreen __instance, Profile __0)
        {
            var r = current;
            if (r == null || __0 == null || r.api.Headless()) return;
            r.SetProfile(__0.ProfileId);
            r.transportLost = false;
            r.discover = r.terminal == Guid.Empty;
            r.active = false;
            r.generation++;
            r.available = r.opening = null;
            r.next = 0;
            var original = (DefaultUIButton)r.api.Play.GetValue(__instance);
            if (r.play != original)
            {
                if (r.button != null) Object.Destroy(r.button.gameObject);
                r.button = null;
                r.play = original;
            }
            r.SetVisible(false);
        }

        private void SetVisible(bool show)
        {
            if (show && button == null)
            {
                var parent = play.transform.parent;
                button = Object.Instantiate(play, parent, false);
                button.name = "ModernTarkovReconnect";
                button.transform.SetSiblingIndex(play.transform.GetSiblingIndex());
                if (ReferenceEquals(button.OnClick, play.OnClick))
                {
                    Object.Destroy(button.gameObject);
                    button = null;
                    available = null;
                    log.LogWarning("Fika reconnect button shares the original click event. Skipping.");
                    return;
                }
                button.OnClick.RemoveAllListeners();
                button.OnClick.AddListener(() => Open(false));
                button.SetRawText("重新连接", play.HeaderSize);
                if (parent.GetComponent<VerticalLayoutGroup>() == null &&
                    parent.GetComponent<GridLayoutGroup>() == null)
                {
                    var rect = (RectTransform)button.transform;
                    rect.anchoredPosition += Vector2.up * (rect.rect.height + 4f);
                }
            }
            if (button == null) return;
            if (button.gameObject.activeSelf != show) button.gameObject.SetActive(show);
            if (show && button.Interactable != play.Interactable) button.Interactable = play.Interactable;
        }

        internal static void Tick()
        {
            var r = current;
            if (r == null) return;
            try
            {
                if (r.interruptedGame != null) r.ReturnFromInterruptedRaid();
                if (r.joining && Input.GetKeyDown(KeyCode.Escape)) r.cancelled = true;
                r.UpdateMenu();
            }
            catch (Exception e)
            {
                r.next = Now + r.refresh;
                r.available = r.opening = null;
                r.log.LogError($"Fika recovery: {e.GetBaseException().Message}");
            }
        }

        private Task<Room> Check()
        {
            var id = profile;
            var record = saved;
            var filter = new RaidSettings();
            return Task.Run(() => api.Find(id, record, filter));
        }

        private void UpdateMenu()
        {
            if (opening != null && Now >= expires)
            {
                log.LogWarning("Fika reconnect timed out waiting for the matching screen.");
                opening = null;
            }
            if (lookup != null && lookup.IsCompleted)
            {
                var done = lookup;
                lookup = null;
                next = Now + refresh;
                if (done.IsFaulted)
                {
                    log.LogWarning($"Fika room check failed: {done.Exception.GetBaseException().Message}");
                    if (queryGeneration == generation) available = null;
                }
                else if (queryGeneration == generation && !active)
                {
                    available = done.Result?.Raid == terminal ? null : done.Result;
                    discover = false;
                    if (available == null)
                    {
                        terminal = saved?.Raid ?? terminal;
                        if (saved != null) Save(null);
                        interrupted = false;
                    }
                    else if (saved == null) Save(available);
                }
            }
            var visible = !active && !joining && opening == null && play != null && play.isActiveAndEnabled;
            SetVisible(visible && available != null);
            if (!visible) return;
            if (available != null && interrupted && auto && play.Interactable)
            {
                Open(true);
                return;
            }
            if (lookup == null && (saved != null || discover) && Now >= next)
            {
                queryGeneration = generation;
                lookup = Check();
            }
        }

        private bool automatic;
        private void Open(bool retry)
        {
            if (opening != null || joining || available == null || play == null ||
                !play.isActiveAndEnabled || !play.Interactable) return;
            interrupted = false;
            automatic = retry;
            opening = available;
            expires = Now + 12;
            SetVisible(false);
            log.LogInfo($"Fika reconnect opening {opening.Location}, started={opening.Started}, automatic={retry}.");
            selecting = true;
            try { play.OnClick.Invoke(); }
            finally
            {
                if (selecting)
                {
                    log.LogWarning("Fika reconnect did not reach side selection.");
                    opening = null;
                }
                selecting = false;
            }
        }

        // Scope this redirect to our own invocation of the native play button.
        // method_52 retains EFT's normal location and equipment checks.
        private static bool Select(MainMenuControllerClass __instance)
        {
            var r = current;
            if (r == null || !r.selecting || r.opening == null) return true;
            r.selecting = false;
            var room = r.opening;
            var session = __instance.ISession;
            var settings = __instance.RaidSettings_0;
            if (session?.Profile?.ProfileId == r.profile && settings != null)
            {
                foreach (var location in session.LocationSettings.locations.Values)
                {
                    if (location.Id != room.Location) continue;
                    settings.SelectedLocation = location;
                    settings.Side = room.Side;
                    settings.SelectedDateTime = room.Time;
                    settings.RaidMode = ERaidMode.Local;
                    __instance.method_52();
                    return false;
                }
            }
            r.opening = null;
            r.log.LogWarning("Fika recovery could not resolve the current profile and map.");
            return true;
        }

        private static void Refreshed(MonoBehaviour __instance)
        {
            if (current != null) current.browserList = __instance;
        }

        private static void JoiningFromList(string __0, string __1, Button __2, ref bool __3)
        {
            var r = current;
            // Native rows include the manual shortcut. A waiting room uses normal entry.
            if (r != null && __3 && __2 != null && r.browserList != null &&
                r.browserList.isActiveAndEnabled && r.api.WaitingRoom(r.browserList, __1, __0))
                __3 = false;
        }

        private static void BrowserReady(MonoBehaviour __instance)
        {
            var r = current;
            if (r == null || r.joining || r.opening == null) return;
            var room = r.opening;
            r.opening = null;
            var settings = (RaidSettings)r.api.Settings.GetValue(__instance);
            if (settings?.LocationId != room.Location || settings.Side != room.Side ||
                settings.SelectedDateTime != room.Time || r.api.ProfileOfClient()?.ProfileId != r.profile)
            {
                r.log.LogWarning("Fika reconnect stopped because the active profile or raid settings changed.");
                return;
            }
            r.joining = true;
            r.cancelled = false;
            _ = r.Resume(__instance, room, ++r.generation);
        }

        private async Task Resume(MonoBehaviour browser, Room room, int token)
        {
            bool accepted = false;
            bool Valid() => token == generation && browser != null && browser.isActiveAndEnabled;
            try
            {
                // Let the accept screen finish Start and the first native lobby refresh.
                await Task.Yield();
                if (!Valid() || cancelled) return;
                api.Loading.Invoke(browser, new object[] { true });
                int attempts = automatic ? 12 : 1;
                for (int i = 0; i < attempts; ++i)
                {
                    var until = Now + (i == 0 ? 0 : 5);
                    while (Valid() && !cancelled && Now < until) await Task.Delay(100);
                    if (!Valid() || cancelled) return;
                    try
                    {
                        var confirmed = await Check();
                        if (!Valid() || cancelled) return;
                        if (!SameRoom(room, confirmed))
                        {
                            log.LogWarning("Fika reconnect room or membership changed during selection.");
                            available = null;
                            Save(null);
                            return;
                        }
                        if (!automatic)
                        {
                            // Use the same enabled row, loading UI and accept callback as a manual Fika rejoin.
                            // ToggleLoading(false) synchronously starts ServerQuery and refreshes the rows.
                            api.Loading.Invoke(browser, new object[] { false });
                            var join = api.JoinButton(browser, confirmed.Host);
                            if (join == null || !api.CurrentRoom(browser, confirmed, profile))
                            {
                                accepted = true; // Leave the native list open.
                                log.LogWarning("Fika reconnect has no matching enabled row for the confirmed phase.");
                                return;
                            }
                            log.LogInfo($"Fika reconnect using native room button, started={confirmed.Started}.");
                            join.onClick.Invoke();
                            accepted = true;
                            return;
                        }
                        api.SetLocation(room.Location);
                        log.LogInfo($"Fika reconnect attempt {i + 1}/{attempts}.");
                        // The host may have started between the menu poll and this attempt.
                        var ok = await api.Join(profile, room.Host, null, confirmed.Started);
                        if (!Valid() || cancelled) return;
                        if (!ok) continue;
                        if (api.GuidOfRaid() != room.Raid || api.Group() != room.Host)
                        {
                            log.LogWarning("Fika room changed during reconnect. Cancelled.");
                            return;
                        }
                    }
                    catch (Exception e)
                    {
                        log.LogWarning($"Fika reconnect failed: {e.GetBaseException().Message}");
                        continue;
                    }
                    var accept = (DefaultUIButton)api.Accept.GetValue(browser);
                    if (accept == null) return;
                    accept.OnClick.Invoke();
                    accepted = true;
                    return;
                }
            }
            catch (Exception e)
            {
                log.LogError($"Fika matchmaking: {e.GetBaseException().Message}");
            }
            finally
            {
                joining = false;
                if (!accepted && Valid())
                {
                    try
                    {
                        var back = (DefaultUIButton)api.Back.GetValue(browser);
                        if (back != null) back.OnClick.Invoke();
                        else api.Loading.Invoke(browser, new object[] { false });
                    }
                    catch (Exception e) { log.LogWarning(e.GetBaseException().Message); }
                }
            }
        }

        private static bool SameRoom(Room a, Room b) =>
            a != null && b != null && a.Raid != Guid.Empty && a.Raid == b.Raid &&
            a.Host == b.Host && a.Location == b.Location && a.Side == b.Side && a.Time == b.Time;

        internal static bool WarnHost => current?.warnHost == true;
        internal static object ActiveClient => CanRecover ? current.client : null;
        internal static bool FastAllowed => current?.auto == true && CanRecover;
        internal static void StopRetries()
        {
            if (current != null) current.manualOnly = true;
        }
        internal static bool CanRecover => current != null && current.active && !current.transportLost &&
            current.client != null && current.saved != null && current.api.Client() && !current.api.Spectator();
    }
}
#endif
