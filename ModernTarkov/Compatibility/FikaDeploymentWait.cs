using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;

namespace ModernTarkov.Compatibility
{
    internal static partial class FikaStartupDisconnect
    {
        private static readonly ConditionalWeakTable<object, Stopwatch> Waits = new ConditionalWeakTable<object, Stopwatch>();
        private static FieldInfo hostServer, clientReady;
        private static MethodInfo hostAmount, clientAmount;
        private static Func<bool> headless, headlessGame;
        private static int timeout;

        private static void InstallWaits(Assembly assembly, int seconds)
        {
            var harmony = new Harmony(Plugin.PluginId + ".fika-deployment-wait");
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.DeclaredOnly |
                                           BindingFlags.NonPublic | BindingFlags.Public;
                Type Fika(string name) => assembly.GetType("Fika.Core." + name, true);
                var host = Fika("Main.GameMode.HostGameController");
                var remote = Fika("Main.GameMode.ClientGameController");
                var client = Fika("Networking.FikaClient");
                var server = Fika("Networking.FikaServer");
                var utils = Fika("Main.Utils.FikaBackendUtils");
                Func<bool> Flag(string name)
                {
                    var getter = utils.GetMethod(name, BindingFlags.Static | BindingFlags.Public |
                        BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (getter?.ReturnType != typeof(bool) || getter.IsGenericMethod)
                        throw new MissingMethodException(utils.FullName, name);
                    return (Func<bool>)getter.CreateDelegate(typeof(Func<bool>));
                }
                headless = Flag("get_IsHeadless");
                headlessGame = Flag("get_IsHeadlessGame");
                hostServer = host.GetField("_server", flags);
                clientReady = client.GetField("HostReady", flags);
                hostAmount = server.GetMethod("get_PlayerAmount", flags, null, Type.EmptyTypes, null);
                clientAmount = client.GetMethod("get_PlayerAmount", flags, null, Type.EmptyTypes, null);
                if (hostServer?.FieldType != server || clientReady?.FieldType != typeof(bool) ||
                    hostAmount?.ReturnType != typeof(int) || clientAmount?.ReturnType != typeof(int))
                    throw new InvalidOperationException("Unexpected Fika wait controller fields.");
                timeout = seconds;
                foreach (var controller in new[] { host, remote })
                {
                    var wait = controller.GetMethod("WaitForOtherPlayersToLoad", flags, null, Type.EmptyTypes, null);
                    var state = wait?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
                    var move = state?.GetMethod("MoveNext", flags, null, Type.EmptyTypes, null);
                    if (wait?.ReturnType != typeof(Task) || move?.ReturnType != typeof(void) ||
                        !typeof(IAsyncStateMachine).IsAssignableFrom(state))
                        throw new MissingMethodException(controller.FullName, "WaitForOtherPlayersToLoad");
                    harmony.Patch(move, transpiler: new HarmonyMethod(typeof(FikaStartupDisconnect), nameof(AdjustWait)));
                }
                log.LogInfo($"Fika {version} dynamic deployment waits installed (host timeout {seconds}s).");
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                log.LogWarning($"Skipping dynamic deployment waits for Fika {version}: {error.Message}");
            }
        }

        // Only alter the two loop comparisons. Keep progress, ready increments,
        // RemoteNetId binding and all outgoing packets under Fika's control.
        private static IEnumerable<CodeInstruction> AdjustWait(IEnumerable<CodeInstruction> instructions,
            MethodBase original)
        {
            var state = original.DeclaringType;
            var host = state.DeclaringType == hostServer.DeclaringType;
            var owner = state.GetField(host ? "<>4__this" : "<client>5__3",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (owner?.FieldType != (host ? hostServer.DeclaringType : clientReady.DeclaringType))
                throw new InvalidOperationException("Unexpected Fika wait state owner.");

            var code = new List<CodeInstruction>(instructions);
            var matches = 0;
            for (var i = 0; i < code.Count; i++)
            {
                yield return code[i];
                if (i + 1 >= code.Count || code[i].opcode != OpCodes.Ldfld ||
                    !(code[i].operand is FieldInfo field) || field.DeclaringType != state ||
                    field.Name != "<expectedPlayers>5__2" || field.FieldType != typeof(float) ||
                    code[i + 1].opcode != OpCodes.Blt) continue;
                matches++;
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldfld, owner);
                yield return CallHook(host ? nameof(HostTarget) : nameof(ClientTarget));
            }
            if (matches != 2) throw new InvalidOperationException("Unexpected Fika deployment comparisons.");
        }

        private static float HostTarget(float expected, object controller)
        {
            if (headless()) return expected;
            var server = hostServer.GetValue(controller);
            var elapsed = Waits.GetValue(controller, _ => Stopwatch.StartNew()).Elapsed.TotalSeconds;
            return Target(expected, (int)hostAmount.Invoke(server, null), timeout > 0 && elapsed >= timeout);
        }

        private static float ClientTarget(float expected, object client)
        {
            if (client == null || headlessGame()) return expected;
            return Target(expected, (int)clientAmount.Invoke(client, null), (bool)clientReady.GetValue(client));
        }

        private static float Target(float expected, int current, bool released) =>
            released ? 0 : Math.Min(expected, Math.Max(1, current));
    }
}
