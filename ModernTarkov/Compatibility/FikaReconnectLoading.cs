#if !SPT41
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BepInEx.Logging;
using EFT;
using HarmonyLib;

namespace ModernTarkov.Compatibility
{
    internal sealed partial class FikaReconnect
    {
        private bool transportLost;

        // After a confirmed timeout Fika destroys its client. The original async
        // startup must unwind before a fresh attempt can own the scene.
        private static void InstallLoadingChecks(Assembly assembly, Version version, ManualLogSource logger)
        {
            var hooks = new Harmony(Plugin.PluginId + ".fika-reconnect-loading");
            try
            {
                var controller = assembly.GetType("Fika.Core.Main.GameMode.ClientGameController", true);
                var game = assembly.GetType("Fika.Core.Main.GameMode.CoopGame", true);
                var creator = assembly.GetType("Fika.Core.Main.Patches.LocalGame.TarkovApplication_LocalGameCreator_Patch", true);
                void Check(Type type, string name, params Type[] args)
                {
                    const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.NonPublic | BindingFlags.Public;
                    var method = type.GetMethod(name, flags | BindingFlags.ExactBinding |
                        (type == creator ? BindingFlags.Static : BindingFlags.Instance), null, args, null);
                    var state = method?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
                    var move = state?.GetMethod("MoveNext", flags | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    if (method?.ReturnType != typeof(Task) || method.IsGenericMethod || move?.ReturnType != typeof(void) ||
                        !typeof(IAsyncStateMachine).IsAssignableFrom(state))
                        throw new MissingMethodException(type.FullName, name);
                    hooks.Patch(move, transpiler: new HarmonyMethod(typeof(FikaReconnect), nameof(WatchDelay)));
                }
                Check(creator, "WaitForServerToReceiveLocation");
                Check(controller, "WaitForHostToLoad");
                Check(controller, "WaitForHostToStart");
                Check(controller, "WaitForOtherPlayersToLoad");
                Check(controller, "ReceiveSpawnPoint", typeof(Profile));
                Check(controller, "InitInteractables");
                Check(controller, "InitExfils");
                Check(controller, "GetWeather");
                Check(controller, "RetrieveLootFromServer", typeof(bool), typeof(LocationSettingsClass.Location));
                Check(game, "GetReconnectProfile", typeof(string));
                Check(game, "Reconnect");
                logger.LogInfo($"Fika {version} interrupted loading checks installed.");
            }
            catch (Exception error)
            {
                hooks.UnpatchSelf();
                logger.LogWarning($"Skipping interrupted loading checks for Fika {version}: {error.Message}");
            }
        }

        private static IEnumerable<CodeInstruction> WatchDelay(IEnumerable<CodeInstruction> instructions)
        {
            var milliseconds = typeof(Task).GetMethod(nameof(Task.Delay), new[] { typeof(int) });
            var duration = typeof(Task).GetMethod(nameof(Task.Delay), new[] { typeof(TimeSpan) });
            var check = typeof(FikaReconnect).GetMethod(nameof(CheckTransport), BindingFlags.Static | BindingFlags.NonPublic);
            var found = false;
            foreach (var step in instructions)
            {
                if (step.Calls(milliseconds) || step.Calls(duration))
                {
                    found = true;
                    yield return new CodeInstruction(OpCodes.Call, check).MoveLabelsFrom(step);
                }
                yield return step;
            }
            if (!found) throw new InvalidOperationException("Unexpected Fika loading loop.");
        }

        private static void CheckTransport()
        {
            if (current?.transportLost == true)
                throw new TimeoutException("Fika disconnected while loading. The raid can be checked again from the menu.");
        }
    }
}
#endif
