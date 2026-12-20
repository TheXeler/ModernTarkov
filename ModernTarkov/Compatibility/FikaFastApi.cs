#if !SPT41
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.InputSystem;
using HarmonyLib;

namespace ModernTarkov.Compatibility
{
    internal static partial class FikaStartupDisconnect
    {
        private static FastApi fast;
        private const int ChecksPerPhase = 12, RetrySeconds = 5, LateRetrySeconds = 10;
        private const int MaxChecks = 2 * ChecksPerPhase, FirstPhase = ChecksPerPhase * RetrySeconds;
        private const int FastWindow = FirstPhase + ChecksPerPhase * LateRetrySeconds;
        private static int warningDelay;

        internal static void ConfigureFast(ConfigFile config)
        {
            const string group = "Fika.Reconnect";
            if (!config.Bind(group, "FastReconnect", true,
                "Keep the running raid during short interruptions. Requires matching host and server.").Value) return;
            warningDelay = config.Bind(group, "ConnectionWarningDelay", 3,
                new ConfigDescription("Seconds without a round trip before suspending local input.",
                    new AcceptableValueRange<int>(2, 10))).Value;
        }

        private sealed class FastApi
        {
            internal readonly MethodInfo Update, HostReceive, ClientReceive, Send, Force, Input, Inventory, Disconnect;
            internal readonly FieldInfo Timeout, Operations, Callbacks, NetId, UiEnabled;
            internal readonly MethodInfo ClientHandler, Sync;
            internal readonly object Reliable;
            internal readonly Func<object, byte[]> Buffer;
            internal readonly Func<object, int> Offset, Length;
            internal readonly Func<object, float> Silence;
            internal FastApi(Assembly assembly)
            {
                Type F(string name) => assembly.GetType("Fika.Core." + name, true);
                Type Net(string name) => F("Networking.LiteNetLib." + name);
                var peer = Net("NetPeer");
                var lite = Net("LiteNetPeer");
                var reader = Net("NetPacketReader");
                var delivery = Net("DeliveryMethod");
                var reason = Net("DisconnectReason");
                var client = F("Networking.FikaClient");
                var manager = assembly.GetType("LiteNetLib.LiteNetManager", true);
                var player = F("Main.Players.FikaPlayer");
                var inventory = F("Main.ClientClasses.ClientInventoryController");
                var state = inventory.GetNestedType("ServerOperationStatus", BindingFlags.Public | BindingFlags.NonPublic)
                    ?? throw new TypeLoadException("ServerOperationStatus");
                if (peer.BaseType != lite || reader.BaseType != Net("Utils.NetDataReader") ||
                    !reason.IsEnum || !delivery.IsEnum) throw new TypeLoadException("Fika transport");
                Reliable = Enum.Parse(delivery, "ReliableOrdered");
                Member(lite, "NetManager", manager);
                UiEnabled = Member(typeof(EFT.UI.UIEventSystem), "bool_1", typeof(bool));
                ClientHandler = Signature(client, "get_CoopHandler", false, F("Main.Components.CoopHandler"));
                Sync = Signature(ClientHandler.ReturnType, "SyncPlayersWithClients", false, typeof(void));
                Timeout = Member(manager, "DisconnectTimeout", typeof(int));
                Update = Signature(lite, "Update", false, typeof(void), typeof(float));
                HostReceive = Signature(F("Networking.FikaServer"), "OnNetworkReceive", false, typeof(void),
                    peer, reader, typeof(byte), delivery);
                ClientReceive = Signature(client, "OnNetworkReceive", false, typeof(void), peer, reader, typeof(byte), delivery);
                Send = Signature(lite, "Send", false, typeof(void), typeof(byte[]), delivery);
                Disconnect = Signature(lite, "Disconnect", false, typeof(void));
                Force = Signature(manager, "DisconnectPeerForce", false, typeof(void), lite, reason,
                    typeof(SocketError), Net("NetPacket"));
                Operations = Member(client, "_inventoryOperations", typeof(Queue<BaseInventoryOperationClass>));
                Callbacks = Member(player, "OperationCallbacks", typeof(Dictionary<,>).MakeGenericType(typeof(uint),
                    typeof(Action<>).MakeGenericType(state)));
                NetId = Member(player, "NetId", typeof(int));
                Inventory = Signature(inventory, "vmethod_1", false, typeof(void), typeof(BaseInventoryOperationClass), typeof(Callback));
                Input = Signature(typeof(InputNode), "TranslateInput", false, typeof(void),
                    typeof(List<ECommand>), typeof(float[]).MakeByRefType(), typeof(ECursorResult).MakeByRefType());

                Func<object, T> Getter<T>(Type type, string property)
                {
                    var method = Signature(type, "get_" + property, false, typeof(T));
                    var value = Expression.Parameter(typeof(object));
                    return Expression.Lambda<Func<object, T>>(Expression.Call(Expression.Convert(value, type), method), value).Compile();
                }
                Buffer = Getter<byte[]>(reader.BaseType, "RawData");
                Offset = Getter<int>(reader.BaseType, "Position");
                Length = Getter<int>(reader.BaseType, "AvailableBytes");
                Silence = Getter<float>(lite, "TimeSinceLastPacket");
            }
        }

        private static void InstallFast(Assembly assembly)
        {
            if (warningDelay == 0) return;
            var harmony = new Harmony(Plugin.PluginId + ".fika-fast-reconnect");
            try
            {
                fast = new FastApi(assembly);
                HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(FikaStartupDisconnect), name);
                harmony.Patch(fast.Update, transpiler: Hook(nameof(ConnectedTimeout)));
                harmony.Patch(fast.HostReceive, prefix: Hook(nameof(HostControl)));
                harmony.Patch(fast.ClientReceive, prefix: Hook(nameof(ClientControl)));
                harmony.Patch(fast.Input, prefix: Hook(nameof(LimitInput)));
                harmony.Patch(fast.Inventory, prefix: Hook(nameof(LimitInventory)));
                ClientVersionPatch.Register(Feature.FikaContinuity);
                log.LogInfo($"Fika {version} fast reconnect ready for negotiation ({ChecksPerPhase} x {RetrySeconds}s + {ChecksPerPhase} x {LateRetrySeconds}s).");
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                fast = null;
                log.LogWarning($"Skipping Fika {version} fast reconnect: {error.GetBaseException().Message}");
            }
        }

        // The second timeout belongs to ShutdownRequested. Never extend shutdown
        // or mutate the shared manager timeout for other peers.
        private static IEnumerable<CodeInstruction> ConnectedTimeout(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            int matches = 0;
            for (int i = 0; i < code.Count; i++)
            {
                yield return code[i];
                if (!code[i].LoadsField(fast.Timeout)) continue;
                if (++matches != 1) continue;
                if (i + 9 >= code.Count || code[i+1].opcode != OpCodes.Conv_R4 ||
                    code[i+2].opcode != OpCodes.Ble_Un || !code[i+9].Calls(fast.Force))
                    throw new InvalidOperationException("Unexpected Fika connected timeout branch.");
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return CallHook(nameof(PeerTimeout));
            }
            if (matches != 2) throw new InvalidOperationException("Unexpected timeout count.");
        }
    }
}
#endif
