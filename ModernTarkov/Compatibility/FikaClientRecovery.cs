using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using EFT;
using HarmonyLib;

namespace ModernTarkov.Compatibility
{
    internal static partial class FikaStartupDisconnect
    {
        private const int RecoverySeconds = 120;
        private static FieldInfo myPlayer, sender;
        private static MethodInfo destroySender;
        private static readonly ConditionalWeakTable<object, Stopwatch> ProfileWait = new ConditionalWeakTable<object, Stopwatch>();
        private static readonly ConditionalWeakTable<object, Stopwatch> WorldWait = new ConditionalWeakTable<object, Stopwatch>();

        private static void InstallClientRecovery(Assembly assembly)
        {
            var harmony = new Harmony(Plugin.PluginId + ".fika-client-recovery");
            try
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                           BindingFlags.Instance | BindingFlags.DeclaredOnly;
                Type Fika(string name) => assembly.GetType("Fika.Core." + name, true);
                var client = Fika("Networking.FikaClient");
                var game = Fika("Main.GameMode.CoopGame");
                var packetSender = Fika("Main.PacketHandlers.IPacketSender");
                myPlayer = client.GetField("MyPlayer", flags);
                sender = playerType.GetField("PacketSender", flags);
                destroySender = packetSender.GetMethod("DestroyThis", flags, null, Type.EmptyTypes, null);
                var drop = client.GetMethod("OnPeerDisconnected", flags | BindingFlags.ExactBinding, null,
                    new[] { Fika("Networking.LiteNetLib.NetPeer"), Fika("Networking.LiteNetLib.DisconnectInfo") }, null);
                if (myPlayer?.FieldType != playerType || sender?.FieldType != packetSender ||
                    destroySender?.ReturnType != typeof(void) || drop?.ReturnType != typeof(void))
                    throw new InvalidOperationException("Unexpected Fika client disconnect signature.");
                harmony.Patch(drop, transpiler: new HarmonyMethod(typeof(FikaStartupDisconnect), nameof(SafeTimeout)));
                foreach (var phase in new[] { "GetReconnectProfile", "Reconnect" })
                {
                    var args = phase == "Reconnect" ? Type.EmptyTypes : new[] { typeof(string) };
                    var method = game.GetMethod(phase, flags | BindingFlags.ExactBinding, null, args, null);
                    var state = method?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
                    var move = state?.GetMethod("MoveNext", flags, null, Type.EmptyTypes, null);
                    if (method?.ReturnType != typeof(Task) || move?.ReturnType != typeof(void) ||
                        !typeof(IAsyncStateMachine).IsAssignableFrom(state))
                        throw new MissingMethodException(game.FullName, phase);
                    harmony.Patch(move, transpiler: new HarmonyMethod(typeof(FikaStartupDisconnect), nameof(BoundRecovery)));
                }
                log.LogInfo($"Fika {version} client timeout and reconnect checks installed.");
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                log.LogWarning($"Skipping client recovery for Fika {version}: {error.Message}");
            }
        }

        // A timeout can precede MyPlayer creation. Keep Fika's notification,
        // network teardown and PeerDisconnected event in either case.
        private static IEnumerable<CodeInstruction> SafeTimeout(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var matches = 0;
            for (var i = 0; i < code.Count; i++)
            {
                yield return code[i];
                if (i + 2 >= code.Count || !code[i].LoadsField(myPlayer) ||
                    !code[i + 1].LoadsField(sender) || !code[i + 2].Calls(destroySender)) continue;
                matches++;
                yield return CallHook(nameof(ReleaseSender));
                i += 2;
            }
            if (matches != 1) throw new InvalidOperationException("Unexpected Fika timeout cleanup.");
        }

        private static void ReleaseSender(LocalPlayer player)
        {
            if (player == null) return;
            var instance = sender.GetValue(player);
            if (instance != null) destroySender.Invoke(instance, null);
        }

        // Check inside the original async loop. Racing the outer Task would leave
        // the old poller running and able to consume a late response in a new raid.
        private static IEnumerable<CodeInstruction> BoundRecovery(IEnumerable<CodeInstruction> instructions,
            MethodBase original)
        {
            var state = original.DeclaringType;
            var game = state.GetField("<>4__this", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (game?.FieldType != state.DeclaringType) throw new InvalidOperationException("Unexpected reconnect game.");
            var delay = typeof(Task).GetMethod(nameof(Task.Delay), new[] { typeof(int) });
            var matches = 0;
            foreach (var step in instructions)
            {
                if (step.Calls(delay))
                {
                    matches++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(step);
                    yield return new CodeInstruction(OpCodes.Ldfld, game);
                    yield return CallHook(nameof(CheckRecovery));
                }
                yield return step;
            }
            if (matches != 1) throw new InvalidOperationException("Unexpected reconnect polling loop.");
        }

        private static int CheckRecovery(int interval, object game)
        {
            var profile = interval == 250;
            var waits = profile ? ProfileWait : WorldWait;
            if (waits.GetValue(game, _ => Stopwatch.StartNew()).Elapsed.TotalSeconds < RecoverySeconds) return interval;
            var message = $"Fika {version} timed out waiting for {(profile ? "OwnCharacter" : "Finished")} after {RecoverySeconds}s.";
            log.LogWarning(message);
            throw new TimeoutException(message);
        }
    }
}
