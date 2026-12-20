using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Bootstrap;
using EFT.UI;
using HarmonyLib;

namespace ModernTarkovProbe
{
    internal static class ExitTiming
    {
        private static TimingSpan pending;
        private static int mainThread;
        private static long until, cpuStart;
        private static int gcStart;
        private static bool cpuEnabled = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        internal static bool Install(Harmony harmony)
        {
            mainThread = Environment.CurrentManagedThreadId;
            var close = AccessTools.DeclaredMethod(typeof(EFT.UI.Ragfair.RagfairScreen), "Close", Type.EmptyTypes);
            if (close?.ReturnType != typeof(void) || close.IsStatic)
                throw new MissingMethodException("RagfairScreen.Close");
            harmony.Patch(close, finalizer: new HarmonyMethod(typeof(ExitTiming), nameof(Closed)) { priority = Priority.Last });
            return true;
        }

        internal static bool InstallTraders(Harmony harmony)
        {
            Watch(harmony, typeof(TradingScreen), "Close");
            Watch(harmony, typeof(TradingScreen), "method_4");
            Watch(harmony, typeof(MerchantsList), "Show", "IEnumerable`1", "AbstractQuestControllerClass",
                "AbstractAchievementControllerClass", "InventoryController", "IHealthController", "ISession", "Profile");
            Watch(harmony, typeof(TraderScreensGroup), "Show", "GClass3888");
            Watch(harmony, typeof(TraderScreensGroup), "method_4");
            Watch(harmony, typeof(TraderScreensGroup), "method_6", "TraderClass");
            Watch(harmony, typeof(TraderDealScreen), "Show", "TraderClass", "Profile", "InventoryController",
                "ETradeMode", "ItemUiContext", "AbstractQuestControllerClass", "IEnumerable`1");
            Watch(harmony, typeof(TraderDealScreen), "Close");
            Watch(harmony, typeof(QuestsScreen), "Show", "ISession", "InventoryController",
                "AbstractQuestControllerClass", "TraderClass");
            Watch(harmony, typeof(QuestsScreen), "Close");
            Watch(harmony, typeof(TasksScreen), "Show", "InventoryController", "AbstractQuestControllerClass",
                "ISession", "NotesManagerClass", "Boolean");
            Watch(harmony, typeof(TasksScreen), "Close");
            Watch(harmony, typeof(SimpleStashPanel), "Show", "CompoundItem", "InventoryController",
                "ItemContextAbstractClass", "Boolean", "SortingTableItemClass", "EStashSearchAvailability",
                "InventoryController", "EItemsTab");
            return true;
        }

        internal static bool InstallCanvas(Harmony harmony)
        {
            var type = Type.GetType("UnityEngine.UI.CanvasUpdateRegistry, UnityEngine.UI", true);
            Watch(harmony, type, "PerformUpdate");
            return true;
        }

        internal static bool InstallModding(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue("com.choochoo.tradermodding", out var plugin)) return false;
            var assembly = plugin.Instance.GetType().Assembly;
            var script = assembly.GetType("TraderModding.TraderModdingScript", true);
            var utils = assembly.GetType("TraderModding.TraderModdingUtils", true);
            var get = AccessTools.DeclaredMethod(utils, "GetData", new[] { typeof(bool) });
            if (get == null || !get.IsStatic || get.ReturnType != assembly.GetType("TraderModding.TraderData", true))
                throw new MissingMethodException("TraderModdingUtils.GetData");
            Patch(harmony, get);
            Watch(harmony, script, "GetTraderItems");
            Watch(harmony, script, "RefreshEverything", "Boolean");
            return true;
        }

        private static void Watch(Harmony harmony, Type type, string name, params string[] signature)
        {
            foreach (var method in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (method.Name != name || method.ReturnType != typeof(void)) continue;
                var args = method.GetParameters();
                if (args.Length != signature.Length) continue;
                int i = 0;
                while (i < args.Length && args[i].ParameterType.Name == signature[i]) ++i;
                if (i != args.Length) continue;
                Patch(harmony, method);
                return;
            }
            throw new MissingMethodException(type.FullName, name);
        }

        private static void Patch(Harmony harmony, MethodInfo method) =>
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(ExitTiming), nameof(Begin)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(ExitTiming), nameof(End)) { priority = Priority.Last });

        private static void Begin(MethodBase __originalMethod, out TimingSpan __state)
        {
            __state = default;
            // Canvas runs every frame. Avoid reflection or allocating strings outside the exit window.
            if (__originalMethod.Name == "PerformUpdate" && !pending.IsActive &&
                System.Diagnostics.Stopwatch.GetTimestamp() >= until) return;
            __state = Plugin.Report?.Timing?.Begin("exit_stage",
                __originalMethod.DeclaringType.Name + "." + __originalMethod.Name) ?? default;
        }

        private static void End(TimingSpan __state, Exception __exception)
        {
            if (__state.IsActive) __state.End(__exception == null ? "ok" : "exception");
        }

        private static void Closed(Exception __exception)
        {
            if (__exception != null || Environment.CurrentManagedThreadId != mainThread) return;
            if (pending.IsActive) pending.End("superseded");
            cpuStart = CpuTicks();
            gcStart = GC.CollectionCount(0);
            pending = Plugin.Report?.Timing?.Begin("market_exit", "CloseToLateUpdate") ?? default;
            until = System.Diagnostics.Stopwatch.GetTimestamp() + 2 * System.Diagnostics.Stopwatch.Frequency;
        }

        internal static void LateUpdate()
        {
            if (!pending.IsActive) return;
            var span = pending;
            pending = default;
            var end = Plugin.Report?.Timing?.Stamp();
            var cpu = CpuTicks();
            var ms = cpuStart >= 0 && cpu >= cpuStart
                ? ((cpu - cpuStart) / 10000d).ToString("F2", CultureInfo.InvariantCulture) : "na";
            span.End($"cpu_ms={ms} gc0={GC.CollectionCount(0) - gcStart}", end);
        }

        internal static void Reset() { pending = default; until = 0; }

        private static long CpuTicks()
        {
            if (!cpuEnabled) return -1;
            try
            {
                if (GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user))
                    return kernel + user;
            }
            catch (Exception error) { Plugin.Warn(error); }
            cpuEnabled = false;
            return -1;
        }

        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] private static extern bool GetThreadTimes(IntPtr thread,
            out long created, out long exited, out long kernel, out long user);
    }
}
