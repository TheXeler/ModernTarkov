#if !SPT41
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using HarmonyLib;
using Newtonsoft.Json;
using SPT.Common.Http;
using UnityEngine;

namespace ModernTarkov.Compatibility
{
    internal static partial class FikaStartupDisconnect
    {
        private static DeploymentApi deployment;
        private static WeakReference<object> connectedPeer;
        private static object CurrentPeerInstance => connectedPeer != null && connectedPeer.TryGetTarget(out var peer) ? peer : null;
        private static WeakReference<object> firstGame;

        private sealed class DeploymentApi
        {
            internal readonly FieldInfo Queue;
            internal readonly MethodInfo Players, Extracted, Stamp, LocalGame, Controller, Started, GetProfile, Reconnect;
            internal readonly MethodInfo PeerConnected, Init, Create, Loot;
            internal readonly Func<Guid> Raid;
            internal readonly Func<string> Host;
            internal readonly Func<bool> Transit;

            internal DeploymentApi(Assembly assembly)
            {
                Type F(string name) => assembly.GetType("Fika.Core." + name, true);
                var coop = F("Main.Components.CoopHandler");
                var game = F("Main.GameMode.CoopGame");
                var controller = F("Main.GameMode.ClientGameController");
                var peer = F("Networking.LiteNetLib.NetPeer");
                var client = F("Networking.FikaClient");
                var utils = F("Main.Utils.FikaBackendUtils");
                Queue = Member(coop, "_queuedPlayers", typeof(List<int>));
                Players = Signature(coop, "get_Players", false, typeof(Dictionary<,>).MakeGenericType(typeof(int), playerType));
                Extracted = Signature(coop, "get_ExtractedPlayers", false, typeof(List<int>));
                LocalGame = Signature(coop, "get_LocalGameInstance", false, F("Main.GameMode.IFikaGame"));
                Controller = Signature(LocalGame.ReturnType, "get_GameController", false, F("Main.GameMode.BaseGameController"));
                Started = Signature(Controller.ReturnType, "get_RaidStarted", false, typeof(bool));
                Stamp = Signature(peer.BaseType, "get_ConnectTime", false, typeof(long));
                PeerConnected = Signature(client, "OnPeerConnected", false, typeof(void), peer);
                GetProfile = Signature(game, "GetReconnectProfile", false, typeof(Task), typeof(string));
                Reconnect = Signature(utils, "get_IsReconnect", true, typeof(bool));
                Raid = (Func<Guid>)Signature(utils, "get_ServerGuid", true, typeof(Guid)).CreateDelegate(typeof(Func<Guid>));
                Host = (Func<string>)Signature(utils, "get_GroupId", true, typeof(string)).CreateDelegate(typeof(Func<string>));
                Transit = (Func<bool>)Signature(utils, "get_IsTransit", true, typeof(bool)).CreateDelegate(typeof(Func<bool>));
                Init = Move(Signature(game, "InitPlayer", false, typeof(Task), typeof(EFT.Bots.BotControllerSettings)));
                Create = Move(Signature(game, "vmethod_3", false, typeof(Task<LocalPlayer>), typeof(GameWorld),
                    typeof(int), typeof(Vector3), typeof(Quaternion), typeof(string), typeof(string), typeof(EPointOfView),
                    typeof(Profile), typeof(bool), typeof(EUpdateQueue), typeof(Player.EUpdateMode), typeof(Player.EUpdateMode),
                    typeof(CharacterControllerSpawner.Mode), typeof(Func<float>), typeof(Func<float>),
                    typeof(IStatisticsManager), typeof(ISession), typeof(ELocalMode)));
                Loot = Move(Signature(controller, "InitializeLoot", false, typeof(Task), typeof(LocationSettingsClass.Location)));
            }

            private static MethodInfo Move(MethodInfo method)
            {
                var type = method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
                if (type == null || !typeof(IAsyncStateMachine).IsAssignableFrom(type))
                    throw new InvalidOperationException(method.Name + " is no longer async.");
                return Signature(type, "MoveNext", false, typeof(void));
            }
        }

        private static void InstallFirstDeployment(Assembly assembly)
        {
            var harmony = new Harmony(Plugin.PluginId + ".fika-first-deployment");
            try
            {
                deployment = new DeploymentApi(assembly);
                HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(FikaStartupDisconnect), name);
                harmony.Patch(deployment.PeerConnected, postfix: Hook(nameof(NewPeer)));
                harmony.Patch(deployment.Init, transpiler: Hook(nameof(SelectProfile)));
                harmony.Patch(deployment.Create, transpiler: Hook(nameof(FirstUpload)));
                harmony.Patch(deployment.Loot, transpiler: Hook(nameof(FirstUpload)));
                ClientVersionPatch.Register(Feature.FikaDeployment);
                log.LogInfo($"Fika {version} first deployment recovery ready for negotiation.");
                InstallFast(assembly);
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                deployment = null;
                log.LogWarning($"Skipping first deployment recovery for Fika {version}: {error.GetBaseException().Message}");
            }
        }

        private static void NewPeer(object __0)
        {
            connectedPeer = new WeakReference<object>(__0);
            firstGame = null;
        }

        // A missing character is meaningful only if the host also rules out
        // an outstanding spawn, an earlier deployment and a completed extraction.
        private static bool CanCreate(bool deployed, bool received, bool queued, bool present, bool extracted) =>
            !deployed && !received && !queued && !present && !extracted;

        private static void ReportCharacter(object server, object peer, Seat seat)
        {
            if (deployment == null || !ClientVersionPatch.IsEnabled(Feature.FikaDeployment) || deployment.Transit()) return;
            var coop = handler.GetValue(server);
            if (coop == null) return;
            var game = deployment.LocalGame.Invoke(coop, null);
            if (game == null || !(bool)deployment.Started.Invoke(deployment.Controller.Invoke(game, null), null)) return;
            if (!((Dictionary<string, int>)party.Cached.GetValue(server)).TryGetValue(seat.Id, out var id)) return;
            var present = ((IDictionary)deployment.Players.Invoke(coop, null)).Contains(id);
            foreach (LocalPlayer player in (IEnumerable)humans.Invoke(coop, null))
                if (player != null && player.ProfileId == seat.Id) present = true;
            var fresh = CanCreate(seat.Deployed, seat.ReceivedCharacter,
                ((List<int>)deployment.Queue.GetValue(coop)).Contains(id), present,
                ((List<int>)deployment.Extracted.Invoke(coop, null)).Contains(id));
            _ = Exchange(seat.Id, peer, true, fresh);
        }

        private static async Task<string> Exchange(string id, object peer, bool publish, bool fresh)
        {
            try
            {
                var body = JsonConvert.SerializeObject(new
                {
                    Version = VersionProtocol.Current, Host = deployment.Host(), Raid = deployment.Raid(),
                    Player = id, Connection = (long)deployment.Stamp.Invoke(peer, null), Publish = publish, Fresh = fresh
                });
                return await RequestHandler.PostJsonAsync(VersionProtocol.DeploymentPath, body).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log.LogWarning($"Fika deployment check unavailable: {e.GetBaseException().Message}");
                return "0";
            }
        }

        private static IEnumerable<CodeInstruction> SelectProfile(IEnumerable<CodeInstruction> instructions)
        {
            var count = 0;
            foreach (var step in instructions)
            {
                if (step.Calls(deployment.GetProfile))
                {
                    count++;
                    step.opcode = OpCodes.Call;
                    step.operand = typeof(FikaStartupDisconnect).GetMethod(nameof(ResolveProfile),
                        BindingFlags.NonPublic | BindingFlags.Static);
                }
                yield return step;
            }
            if (count != 1) throw new InvalidOperationException("Unexpected reconnect profile call.");
        }

        private static async Task ResolveProfile(object game, string id)
        {
            var login = ClientVersionPatch.ConnectionFor(Feature.FikaDeployment);
            var peer = CurrentPeerInstance;
            if (login != null && peer != null && !deployment.Transit() && FikaReconnect.CanRecover)
            {
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    if (attempt != 0) await Task.Delay(350);
                    if (!ReferenceEquals(CurrentPeerInstance, peer) || !ReferenceEquals(Singleton<AbstractGame>.Instance, game) ||
                        !FikaReconnect.CanRecover) throw new OperationCanceledException("Fika connection changed.");
                    if (!ReferenceEquals(login, ClientVersionPatch.ConnectionFor(Feature.FikaDeployment))) break;
                    var result = await Exchange(id, peer, false, false);
                    if (!ReferenceEquals(CurrentPeerInstance, peer) || !ReferenceEquals(Singleton<AbstractGame>.Instance, game) ||
                        !FikaReconnect.CanRecover) throw new OperationCanceledException("Fika connection changed.");
                    if (result == "2") break;
                    if (result != "1" || !ReferenceEquals(login, ClientVersionPatch.ConnectionFor(Feature.FikaDeployment))) continue;
                    firstGame = new WeakReference<object>(game);
                    log.LogInfo($"Fika {version} host confirmed missing character. Continuing first deployment.");
                    return;
                }
            }
            await (Task)deployment.GetProfile.Invoke(game, new object[] { id });
        }

        // Keep the original session profile and upload path. InitPlayer's later
        // world-sync branch must still see IsReconnect=true.
        private static IEnumerable<CodeInstruction> FirstUpload(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var count = 0;
            foreach (var step in instructions)
            {
                yield return step;
                if (!step.Calls(deployment.Reconnect)) continue;
                count++;
                yield return CallHook(nameof(UseRestoredCharacter));
            }
            if (count != (original.DeclaringType == deployment.Create.DeclaringType ? 3 : 1))
                throw new InvalidOperationException("Unexpected Fika character upload guards.");
        }

        private static bool UseRestoredCharacter(bool reconnect) =>
            reconnect && !(firstGame != null && firstGame.TryGetTarget(out var game) &&
                ReferenceEquals(game, Singleton<AbstractGame>.Instance));
    }
}
#endif
