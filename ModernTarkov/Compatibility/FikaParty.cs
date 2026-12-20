#if !SPT41
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using EFT;
using HarmonyLib;
using UnityEngine;

namespace ModernTarkov.Compatibility
{
    internal static partial class FikaStartupDisconnect
    {
        private static PartyApi party;

        private sealed class PartyApi
        {
            internal readonly FieldInfo Visual, Ids, Cached, Ready, Increment, Names, SettingsId, HostReady;
            internal readonly MethodInfo Screen, Delete, List, Refresh, BroadcastList, BroadcastParty;
            internal readonly MethodInfo Settings, Add, Receive, Dispatch, Information;
            internal readonly object Ordered;

            internal PartyApi(Assembly assembly)
            {
                Type F(string name) => assembly.GetType("Fika.Core." + name, true);
                var server = F("Networking.FikaServer");
                var client = F("Networking.FikaClient");
                var peer = F("Networking.LiteNetLib.NetPeer");
                var delivery = F("Networking.LiteNetLib.DeliveryMethod");
                var list = F("Networking.Packets.Backend.LoadingScreenPlayersPacket");
                var loading = F("Networking.Packets.Backend.LoadingProfilePacket");
                var settings = F("Networking.Packets.Backend.NetworkSettingsPacket");
                var info = F("Networking.Packets.Backend.InformationPacket");
                var ui = assembly.GetType("LoadingScreenUI", true);
                if (!typeof(MonoBehaviour).IsAssignableFrom(ui) || !delivery.IsEnum || !list.IsValueType ||
                    !info.IsValueType || !settings.IsValueType || loading.GetConstructor(Type.EmptyTypes) == null)
                    throw new TypeLoadException("Unexpected Fika lobby types.");
                Ordered = Enum.Parse(delivery, "ReliableOrdered");
                Visual = Member(server, "_visualProfiles", typeof(Dictionary<Profile, bool>));
                Cached = Member(server, "_cachedConnections", typeof(Dictionary<string, int>));
                Ready = Member(server, "ReadyClients", typeof(int));
                HostReady = Member(server, "HostReady", typeof(bool));
                Increment = Member(info, "ReadyPlayers", typeof(int));
                SettingsId = Member(settings, "ProfileId", typeof(string));
                Ids = Member(list, "NetIds", typeof(int[]));
                Names = Member(list, "Nicknames", typeof(string[]));
                Screen = Signature(ui, "get_Instance", true, ui);
                Delete = Signature(ui, "DeletePlayer", false, typeof(void), typeof(int));
                List = Signature(ui, "GetPlayersPacket", false, list);
                Refresh = Signature(F("Main.Utils.FikaBackendUtils"), "AddPartyMembers", true, typeof(void), Visual.FieldType);
                Settings = Signature(server, "OnNetworkSettingsPacketReceived", false, typeof(void), settings, peer);
                Information = Signature(server, "OnInformationPacketReceived", false, typeof(void), info, peer);
                Add = Signature(server, "OnLoadingScreenPlayersPacketReceived", false, typeof(void), list, peer);
                Receive = Signature(client, "OnLoadingScreenPlayersPacketReceived", false, typeof(void), list);
                Dispatch = Signature(client, "OnNetworkReceive", false, typeof(void), peer,
                    F("Networking.LiteNetLib.NetPacketReader"), typeof(byte), delivery);

                MethodInfo Sender(Type packet)
                {
                    var method = server.GetMethods(Instance).Where(m => m.Name == "SendData" &&
                        m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 && m.ReturnType == typeof(void))
                        .Select(m => m.MakeGenericMethod(packet)).Single(m => m.GetParameters().Select(p => p.ParameterType)
                            .SequenceEqual(new[] { packet.MakeByRefType(), delivery, typeof(bool) }));
                    return method;
                }
                BroadcastList = Sender(list);
                BroadcastParty = Sender(loading);
            }
        }

        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic |
                                              BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private static MethodInfo Signature(Type type, string name, bool shared, Type result, params Type[] args)
        {
            var flags = shared ? (Instance & ~BindingFlags.Instance) | BindingFlags.Static : Instance;
            var method = type.GetMethod(name, flags | BindingFlags.ExactBinding, null, args, null);
            if (method?.ReturnType != result || method.IsGenericMethod || method.IsStatic != shared)
                throw new MissingMethodException(type.FullName, name);
            return method;
        }

        private static FieldInfo Member(Type type, string name, Type expected)
        {
            var field = type.GetField(name, Instance);
            if (field?.FieldType != expected || field.IsStatic) throw new MissingFieldException(type.FullName, name);
            return field;
        }

        private static void InstallParty(Assembly assembly)
        {
            var harmony = new Harmony(Plugin.PluginId + ".fika-party");
            try
            {
                party = new PartyApi(assembly);
                HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(FikaStartupDisconnect), name);
                harmony.Patch(party.Settings, postfix: Hook(nameof(Assigned)));
                harmony.Patch(party.Information, prefix: Hook(nameof(Ready)));
                harmony.Patch(party.Add, prefix: Hook(nameof(CurrentPeer)), postfix: Hook(nameof(PublishList)));
                harmony.Patch(party.Dispatch, prefix: Hook(nameof(Delivery)));
                harmony.Patch(party.Receive, prefix: Hook(nameof(ApplyList)));
                log.LogInfo($"Fika {version} lobby membership and ready checks installed.");
                InstallFirstDeployment(assembly);
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                party = null;
                log.LogWarning($"Skipping party updates for Fika {version}: {error.GetBaseException().Message}");
            }
        }

        private static void Assigned(object __instance, object __0, object __1)
        {
            var id = (string)party.SettingsId.GetValue(__0);
            if (string.IsNullOrEmpty(id)) return;
            var coop = handler.GetValue(__instance);
            if (coop != null && Raids.TryGetValue(coop, out var raid) && raid.Seats.TryGetValue(id, out var old) &&
                old.Owner != null && !ReferenceEquals(old.Owner, __1))
                RemoveFromLobby(__instance, old);
            Bind(__instance, __1, id);
        }

        private static bool CurrentPeer(object __1) =>
            !Connections.TryGetValue(__1, out var seat) || ReferenceEquals(seat.Owner, __1);

        private static bool Ready(object __0, object __1)
        {
            if (!Connections.TryGetValue(__1, out var seat)) return true;
            if (!ReferenceEquals(seat.Owner, __1)) return false;
            // Fika sends the ready increment alone, then binds RemoteNetId in a separate packet.
            return (int)party.Increment.GetValue(__0) != 1 || seat.MarkReady(__1);
        }

        private static bool RaidStarted(object server)
        {
            var coop = handler.GetValue(server);
            if (deployment == null || coop == null) return false;
            var game = deployment.LocalGame.Invoke(coop, null);
            var controller = game == null ? null : deployment.Controller.Invoke(game, null);
            return controller != null && (bool)deployment.Started.Invoke(controller, null);
        }

        private static void RemoveFromLobby(object server, Seat seat)
        {
            if (seat.Ready)
            {
                seat.Ready = false;
                party.Ready.SetValue(server, Math.Max(0, (int)party.Ready.GetValue(server) - 1));
            }
            if (seat.Deployed || RaidStarted(server)) return;
            var cache = (Dictionary<string, int>)party.Cached.GetValue(server);
            var ui = party.Screen.Invoke(null, null) as MonoBehaviour;
            if (ui != null && cache.TryGetValue(seat.Id, out var netId))
                party.Delete.Invoke(ui, new object[] { netId });

            var visual = (Dictionary<Profile, bool>)party.Visual.GetValue(server);
            var removed = visual.Keys.FirstOrDefault(p => p.ProfileId == seat.Id);
            if (removed != null) visual.Remove(removed);
            if ((bool)party.HostReady.GetValue(server) || ui == null) return;

            if (removed != null)
            {
                party.Refresh.Invoke(null, new object[] { visual });
                if (ClientVersionPatch.IsEnabled(Feature.FikaDeployment))
                {
                    var packet = Activator.CreateInstance(profiles.DeclaringType);
                    profiles.SetValue(packet, visual);
                    party.BroadcastParty.Invoke(server, new[] { packet, party.Ordered, false });
                }
            }
            PublishList(server);
        }

        private static void PublishList(object __instance)
        {
            if (!ClientVersionPatch.IsEnabled(Feature.FikaDeployment) || (bool)party.HostReady.GetValue(__instance) ||
                RaidStarted(__instance)) return;
            var ui = party.Screen.Invoke(null, null) as MonoBehaviour;
            if (ui == null) return;
            var packet = party.List.Invoke(ui, null);
            party.BroadcastList.Invoke(__instance, new[] { packet, party.Ordered, false });
        }

        private sealed class Lists
        {
            internal bool Ordered, Synchronized;
            internal object Peer, Source;

            internal bool Accept(object peer, bool ordered, int[] ids, string[] names, out bool replace)
            {
                if (!ReferenceEquals(Peer, peer))
                {
                    Peer = peer;
                    Synchronized = false;
                }
                replace = ordered && ids != null && names != null && ids.Length == names.Length &&
                    Array.IndexOf(ids, 1) >= 0;
                if (replace) Synchronized = true;
                return ordered || !Synchronized;
            }
        }
        private static readonly ConditionalWeakTable<object, Lists> Received = new ConditionalWeakTable<object, Lists>();

        private static void Delivery(object __instance, object __0, object __3)
        {
            var state = Received.GetValue(__instance, _ => new Lists());
            state.Source = __0;
            state.Ordered = party.Ordered.Equals(__3);
        }

        // Only ordered host snapshots are complete. A forwarded client packet
        // contains a single addition and must never delete unrelated entries.
        private static bool ApplyList(object __instance, object __0)
        {
            if (!ClientVersionPatch.IsEnabled(Feature.FikaDeployment)) return true;
            var ui = party.Screen.Invoke(null, null) as MonoBehaviour;
            if (ui == null) return true;
            var incoming = (int[])party.Ids.GetValue(__0);
            var names = (string[])party.Names.GetValue(__0);
            var state = Received.GetValue(__instance, _ => new Lists());
            if (!state.Accept(state.Source, state.Ordered, incoming, names, out var replace)) return false;
            if (!replace) return true;
            var existing = (int[])party.Ids.GetValue(party.List.Invoke(ui, null));
            foreach (var id in existing)
                if (Array.IndexOf(incoming, id) < 0) party.Delete.Invoke(ui, new object[] { id });
            return true;
        }
    }
}
#endif
