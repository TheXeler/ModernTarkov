using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using EFT;
using HarmonyLib;

namespace ModernTarkov.Compatibility
{
    internal static partial class FikaStartupDisconnect
    {
        private static readonly Version MinimumVersion = new Version(2, 2, 6);
        private static readonly Version MaximumVersion = MinimumVersion;
        private static readonly ConditionalWeakTable<object, Roster> Raids = new ConditionalWeakTable<object, Roster>();
        private static readonly ConditionalWeakTable<object, Seat> Connections = new ConditionalWeakTable<object, Seat>();
        private static readonly ConditionalWeakTable<object, Roster> EarlyRaids = new ConditionalWeakTable<object, Roster>();
        private static FieldInfo handler, profiles, request, initial, profileId, ai, lastDisconnect;
        private static MethodInfo peerPlayer, humans, connected, peerCount, reconnectHandler;
        private static FieldInfo snapshotter;
        private static MethodInfo clearSnapshots;
        private static Type peerList, playerType;
        private static ManualLogSource log;
        private static Version version;

        // A seat belongs to a raid. Deployment survives a disconnect, control does not.
        private sealed class Seat
        {
            internal readonly string Id;
            internal object Owner;
            internal bool Deployed;
            internal bool Active;
            internal bool Ready;
            internal bool ReceivedCharacter;
            internal object WaitingRequest;
            internal DateTime RequestExpires;

            internal Seat(string id) => Id = id;

            internal void Bind(object peer)
            {
                if (ReferenceEquals(Owner, peer)) return;
                Owner = peer;
                Active = false;
                Ready = false;
                WaitingRequest = null;
            }

            internal bool BlocksExit(object peer, bool alive, bool present) =>
                ReferenceEquals(Owner, peer) && Active && alive && present;

            internal bool Activate(object peer, string id)
            {
                if (Active || id != Id || !ReferenceEquals(peer, Owner)) return false;
                Active = Deployed = true;
                return true;
            }

            internal void Drop(object peer)
            {
                if (ReferenceEquals(peer, Owner)) Bind(null);
            }

            internal bool MarkReady(object peer)
            {
                if (!ReferenceEquals(Owner, peer) || Ready) return false;
                Ready = true;
                return true;
            }
        }

        private sealed class Roster
        {
#if !SPT41
            internal double ConfirmUntil;
#endif
            internal readonly Dictionary<string, Seat> Seats = new Dictionary<string, Seat>();
            internal object Server;
            internal bool Closed;

            internal Seat Connect(string id, object peer)
            {
                if (!Seats.TryGetValue(id, out var seat))
                    Seats.Add(id, seat = new Seat(id));
                seat.Bind(peer);
                return seat;
            }
        }

        private static bool Supported(Version value, Version minimum, Version maximum) =>
            value >= minimum && (maximum == null || value <= maximum);

        internal static void Install(ManualLogSource logger, int waitSeconds)
        {
            if (!Chainloader.PluginInfos.TryGetValue(FikaPresence.Id, out var plugin))
                return;
            version = plugin.Metadata.Version;
            if (!Supported(version, MinimumVersion, MaximumVersion))
            {
                logger.LogInfo($"Skipping startup disconnect guard for unsupported Fika {version}.");
                return;
            }

            var harmony = new Harmony(Plugin.PluginId + ".fika-startup-disconnect");
            try
            {
                var assembly = plugin.Instance.GetType().Assembly;
                Type Fika(string name) => assembly.GetType("Fika.Core." + name, true);
                var server = Fika("Networking.FikaServer");
                var coop = Fika("Main.Components.CoopHandler");
                var peer = Fika("Networking.LiteNetLib.NetPeer");
                var loading = Fika("Networking.Packets.Backend.LoadingProfilePacket");
                var reconnect = Fika("Networking.Packets.World.ReconnectPacket");
                var player = Fika("Main.Players.FikaPlayer");
                if (!typeof(LocalPlayer).IsAssignableFrom(player) || loading.IsValueType || reconnect.IsValueType)
                    throw new InvalidOperationException("Unexpected player or packet type.");

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
                                           BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                FieldInfo Field(Type type, string name, Type expected)
                {
                    var field = type.GetField(name, flags);
                    if (field?.FieldType != expected)
                        throw new MissingFieldException(type.FullName, name);
                    return field;
                }
                MethodInfo Method(Type type, string name, Type result, params Type[] args)
                {
                    var method = type.GetMethod(name, flags | BindingFlags.ExactBinding, null, args, null);
                    if (method?.ReturnType != result || method.IsGenericMethod)
                        throw new MissingMethodException(type.FullName, name);
                    return method;
                }

                handler = Field(server, "_coopHandler", coop);
                var buffer = Fika("Networking.Snapshotting.PlayerSnapshotter`1")
                    .MakeGenericType(Fika("Networking.Packets.Player.PlayerStateSnapshot"));
                snapshotter = Field(player, "Snapshotter", buffer);
                clearSnapshots = Method(buffer, "Clear", typeof(void));
                profiles = Field(loading, "Profiles", typeof(Dictionary<Profile, bool>));
                request = Field(reconnect, "IsRequest", typeof(bool));
                initial = Field(reconnect, "InitialRequest", typeof(bool));
                profileId = Field(reconnect, "ProfileId", typeof(string));
                peerPlayer = Method(peer, "get_Player", player);
                var load = Method(server, "OnLoadingProfilePacketReceived", typeof(void), loading, peer);
                var drop = Method(server, "OnPeerDisconnected", typeof(void), peer, Fika("Networking.LiteNetLib.DisconnectInfo"));
                var resume = Method(server, "OnReconnectPacketReceived", typeof(void), reconnect, peer);
                var register = Method(coop, "AddClientToBotEnemies", typeof(IEnumerator), typeof(BotsController), typeof(LocalPlayer));

                var net = Fika("Networking.LiteNetLib.NetManager");
                playerType = player;
                peerList = typeof(List<>).MakeGenericType(peer);
                ai = Field(player, "IsObservedAI", typeof(bool));
                lastDisconnect = Field(server, "TimeSinceLastPeerDisconnected", typeof(DateTime));
                humans = Method(coop, "get_HumanPlayers", typeof(List<>).MakeGenericType(player));
                connected = Method(net, "GetConnectedPeers", typeof(void), peerList);
                if (net.BaseType?.FullName != "LiteNetLib.LiteNetManager")
                    throw new InvalidOperationException("Unexpected Fika NetManager base.");
                peerCount = Method(net.BaseType, "get_ConnectedPeersCount", typeof(int));
                var quit = Method(coop, "ProcessQuitting", typeof(void));
                var cleanup = Method(coop, "CleanUpForTransit", typeof(void));
                var attach = Method(server, "set_CoopHandler", typeof(void), coop);
                var receive = Method(server, "OnNetworkReceive", typeof(void), peer,
                    Fika("Networking.LiteNetLib.NetPacketReader"), typeof(byte), Fika("Networking.LiteNetLib.DeliveryMethod"));
                reconnectHandler = resume;
                log = logger;
                HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(FikaStartupDisconnect), name);
                harmony.Patch(load, prefix: Hook(nameof(Loading)));
                harmony.Patch(drop, prefix: Hook(nameof(Disconnected)));
                harmony.Patch(resume, prefix: Hook(nameof(Reconnecting)));
                harmony.Patch(register, postfix: Hook(nameof(Register)));
                harmony.Patch(cleanup, prefix: Hook(nameof(Transit)));
                harmony.Patch(attach, postfix: Hook(nameof(Attached)));
                harmony.Patch(receive, transpiler: Hook(nameof(ObserveSnapshots)));
                harmony.Patch(quit, transpiler: Hook(nameof(CheckParticipants)));
                logger.LogInfo($"Fika {version} deployment, reconnect and host exit guard installed.");
                InstallWaits(assembly, waitSeconds);
                InstallClientRecovery(assembly);
#if !SPT41
                InstallParty(assembly);
#endif
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                logger.LogWarning($"Skipping startup disconnect guard for Fika {version}: {error.Message}");
            }
        }

        private static void Attached(object __instance, object __0)
        {
            if (__0 == null || !EarlyRaids.TryGetValue(__instance, out var raid)) return;
            Raids.GetValue(__0, _ => raid);
            EarlyRaids.Remove(__instance);
        }

        private static void Transit(object __instance)
        {
            if (!Raids.TryGetValue(__instance, out var raid)) return;
            raid.Closed = true;
            foreach (var seat in raid.Seats.Values)
                if (seat.Owner != null)
                {
#if !SPT41
                    ForgetFast(seat.Owner);
#endif
                    Connections.Remove(seat.Owner);
                }
            Raids.Remove(__instance);
        }

        // Read the single incoming profile before Fika replaces it with the party.
        private static bool Loading(object __instance, object __0, object __1)
        {
            if (Connections.TryGetValue(__1, out var previous) && !ReferenceEquals(previous.Owner, __1))
                return false;
            if (!(profiles.GetValue(__0) is Dictionary<Profile, bool> party) || party.Count != 1) return true;
            foreach (var profile in party.Keys)
            {
                Bind(__instance, __1, profile.ProfileId);
#if !SPT41
                if (Connections.TryGetValue(__1, out var seat) && ReferenceEquals(seat.Owner, __1))
                    ReportCharacter(__instance, __1, seat);
#endif
            }
            return true;
        }

        private static void Bind(object server, object peer, string id)
        {
            var coop = handler.GetValue(server);
            if (string.IsNullOrEmpty(id)) return;
            var raid = coop == null
                ? EarlyRaids.GetValue(server, _ => new Roster { Server = server })
                : Raids.GetValue(coop, _ => new Roster { Server = server });
            if (Connections.TryGetValue(peer, out var previous))
            {
                if (previous.Id == id) return;
                previous.Drop(peer);
                Connections.Remove(peer);
            }
            Connections.Add(peer, raid.Connect(id, peer));
        }

        private static void Disconnected(object __instance, object __0)
        {
#if !SPT41
            ForgetFast(__0);
#endif
            if (!Connections.TryGetValue(__0, out var seat)) return;
#if !SPT41
            if (party != null && ReferenceEquals(seat.Owner, __0))
            {
                try { RemoveFromLobby(__instance, seat); }
                catch (TargetInvocationException e) { log.LogWarning($"Fika {version} lobby refresh failed: {e.GetBaseException().Message}"); }
            }
#endif
            seat.Drop(__0);
            // Keep the weak lookup so an already queued snapshot from this peer
            // cannot bind itself again after a disconnect.
        }

        // A reconnect can overtake the original async SpawnPlayer. Retry the native
        // lookup once HumanPlayers contains the character, never from a lite profile.
        private static bool Reconnecting(object __instance, object __0, object __1)
        {
            if (!(bool)request.GetValue(__0)) return true;
            var id = (string)profileId.GetValue(__0);
            var coop = handler.GetValue(__instance);
            if (coop == null) return true;
            foreach (LocalPlayer player in (IEnumerable)humans.Invoke(coop, null))
            {
                if (player == null || player.ProfileId != id) continue;
                if (player.HealthController?.IsAlive != false) return true;
                log.LogWarning($"Fika {version} declined reconnect for a dead character.");
                return false;
            }
            if (!(bool)initial.GetValue(__0) || !Connections.TryGetValue(__1, out var seat) ||
                seat.Id != id || !ReferenceEquals(seat.Owner, __1) || seat.Deployed) return true;
            seat.WaitingRequest = __0;
            seat.RequestExpires = DateTime.UtcNow.AddSeconds(RecoverySeconds);
            log.LogInfo($"Fika {version} waiting for original character creation during reconnect.");
            return false;
        }

        private static void Register(object __instance, LocalPlayer __1, ref IEnumerator __result)
        {
            if (__result == null || __1 == null || (bool)ai.GetValue(__1) ||
                __1.HealthController?.IsAlive != true || string.IsNullOrEmpty(__1.ProfileId) ||
                !Raids.TryGetValue(__instance, out var raid) ||
                !raid.Seats.TryGetValue(__1.ProfileId, out var seat)) return;

            seat.ReceivedCharacter = true;
            if (seat.WaitingRequest != null && seat.Owner != null)
            {
                var packet = seat.WaitingRequest;
                seat.WaitingRequest = null;
                if (DateTime.UtcNow < seat.RequestExpires)
                    reconnectHandler.Invoke(raid.Server, new[] { packet, seat.Owner });
            }
            if (!seat.Deployed) __result = Guard(raid, seat, __1, __result);
        }

        private static IEnumerator Guard(Roster raid, Seat seat, LocalPlayer player, IEnumerator original)
        {
            var hidden = false;
            try
            {
                while (!raid.Closed && player != null && player.ProfileId == seat.Id)
                {
                    if (player.HealthController?.IsAlive != true) yield break;
                    if (!seat.Deployed)
                    {
                        if (!hidden && player.gameObject.activeSelf)
                        {
                            player.gameObject.SetActive(false);
                            hidden = true;
                        }
                        yield return null;
                        continue;
                    }
                    if (hidden)
                    {
                        player.gameObject.SetActive(true);
                        hidden = false;
                    }
                    if (!original.MoveNext()) yield break;
                    yield return original.Current;
                }
            }
            finally
            {
                (original as IDisposable)?.Dispose();
            }
        }

        // Only a snapshot already resolved by Fika to this peer's player can activate it.
        private static void Snapshot(object server, object peer, LocalPlayer player)
        {
            if (!Connections.TryGetValue(peer, out var seat))
            {
                if (player == null || (bool)ai.GetValue(player)) return;
                Bind(server, peer, player.ProfileId);
                if (!Connections.TryGetValue(peer, out seat)) return;
            }
            if (seat.Active || player == null || player.HealthController?.IsAlive != true) return;
            var returning = seat.Deployed;
            if (seat.Activate(peer, player.ProfileId))
            {
                // RemoteTime is relative to the sending Unity process. A restarted
                // client can be minutes behind the last sample for this NetId.
                if (returning)
                {
                    clearSnapshots.Invoke(snapshotter.GetValue(player), null);
                    log.LogInfo($"Fika {version} reset snapshot clock for returning player.");
                }
#if !SPT41
                OfferFast(server, peer, player);
#endif
                log.LogInfo($"Fika {version} {(returning ? "reconnected" : "deployed")} on first player snapshot.");
            }
        }

        private static CodeInstruction CallHook(string name) =>
            new CodeInstruction(OpCodes.Call, typeof(FikaStartupDisconnect).GetMethod(name,
                BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingMethodException(name));

        private static IEnumerable<CodeInstruction> ObserveSnapshots(IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            var code = new List<CodeInstruction>(instructions);
            var locals = __originalMethod.GetMethodBody().LocalVariables;
            var matches = 0;
            for (var i = 0; i < code.Count; i++)
            {
                if (i + 3 < code.Count && code[i].opcode == OpCodes.Ldloc_3 && locals[3].LocalType == playerType &&
                    code[i + 1].LoadsField(snapshotter) && code[i + 3].operand is MethodInfo add &&
                    add.DeclaringType == snapshotter.FieldType && add.Name == "AddSnapshot" &&
                    add.ReturnType == typeof(void) && add.GetParameters().Length == 1)
                {
                    matches++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[i]);
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return new CodeInstruction(OpCodes.Ldloc_3);
                    yield return CallHook(nameof(Snapshot));
                }
                yield return code[i];
            }
            if (matches != 1) throw new InvalidOperationException("Unexpected Fika snapshot dispatch.");
        }

        // Keep the normal hotkey, quit eligibility, transit path, cooldown and Stop call.
        private static IEnumerable<CodeInstruction> CheckParticipants(IEnumerable<CodeInstruction> instructions)
        {
            var counts = 0;
            var dates = 0;
            foreach (var step in instructions)
            {
                if (step.Calls(peerCount))
                {
                    counts++;
                    yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(step);
                    yield return step;
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return CallHook(nameof(Participants));
                }
                else
                {
                    yield return step;
                    if (!step.LoadsField(lastDisconnect)) continue;
                    dates++;
                    yield return CallHook(nameof(DisconnectTime));
                }
            }
            if (counts != 1 || dates != 1) throw new InvalidOperationException("Unexpected Fika quit checks.");
        }

        // Fika initializes the timestamp to tomorrow until the last peer leaves.
        private static DateTime DisconnectTime(DateTime time) => time > DateTime.Now ? DateTime.MinValue : time;

        private static int Participants(object net, int count, object coop)
        {
            if (count == 0) return 0;
            var peers = (IList)Activator.CreateInstance(peerList);
            connected.Invoke(net, new object[] { peers });
            if (peers.Count != count) return count;
            var players = (IList)humans.Invoke(coop, null);
            var active = 0;
#if !SPT41
            var recovering = false;
#endif
            foreach (var peer in peers)
            {
                if (Connections.TryGetValue(peer, out var seat))
                {
                    LocalPlayer current = null;
                    foreach (LocalPlayer player in players)
                    {
                        if (player == null || player.ProfileId != seat.Id) continue;
                        current = player;
                        break;
                    }
#if !SPT41
                    if (FastPending(peer))
                    {
                        if (current != null && current.HealthController?.IsAlive == true) recovering = true;
                        continue;
                    }
#endif
                    if (seat.BlocksExit(peer, current?.HealthController?.IsAlive != false, current != null)) active++;
#if !SPT41
                    if (ReferenceEquals(seat.Owner, peer) && !seat.Active &&
                        (current != null ? current.HealthController?.IsAlive == true : !seat.Deployed))
                        recovering = true;
#endif
                }
                else
                {
                    // Unknown peers may have connected during transit. Only a live
                    // bound player still present in HumanPlayers should block exit.
                    var player = peerPlayer.Invoke(peer, null) as LocalPlayer;
                    if (player != null && players.Contains(player) && player.HealthController?.IsAlive != false)
                        active++;
                }
            }
            log.LogInfo($"Fika {version} host exit: {active} active participants, {count} connected peers.");
#if !SPT41
            if (active == 0 && recovering && FikaReconnect.WarnHost && Raids.TryGetValue(coop, out var raid))
            {
                var now = UnityEngine.Time.realtimeSinceStartupAsDouble;
                if (now >= raid.ConfirmUntil)
                {
                    raid.ConfirmUntil = now + 5;
                    NotificationManagerClass.DisplayWarningNotification(
                        "仍有队员正在加载或重连。结束战局后无法返回，5 秒内再次按退出键确认。",
                        EFT.Communications.ENotificationDurationType.Long);
                    return 1;
                }
                raid.ConfirmUntil = 0;
            }
#endif
            return active;
        }
    }
}
