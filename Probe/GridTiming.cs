using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using EFT.UI.DragAndDrop;
using EFT.UI.Ragfair;
using HarmonyLib;

namespace ModernTarkovProbe
{
    // Measure the virtual calls in GridView.Close only. A global ItemView.Kill hook would
    // also count unrelated pooled views and miss overrides which don't call base.Kill.
    internal static class GridTiming
    {
        private static FieldInfo views;
        private static MethodInfo kill;
        [ThreadStatic] private static Batch current;

        private sealed class Batch
        {
            internal TimingSpan Span;
            internal int Before, Calls;
            internal long Ticks;
            internal bool Magnified;
        }

        internal static bool Install(Harmony harmony)
        {
            var close = AccessTools.DeclaredMethod(typeof(GridView), "Close", Type.EmptyTypes);
            kill = AccessTools.DeclaredMethod(typeof(ItemView), "Kill", Type.EmptyTypes);
            views = AccessTools.DeclaredField(typeof(GridView), "ItemViews");
            if (close?.ReturnType != typeof(void) || close.IsStatic ||
                kill?.ReturnType != typeof(void) || kill.IsStatic || !kill.IsVirtual ||
                views?.FieldType != typeof(Dictionary<string, ItemView>) || views.IsStatic)
                throw new MissingMethodException("Unexpected GridView.Close or ItemView.Kill");
            harmony.Patch(close, prefix: new HarmonyMethod(typeof(GridTiming), nameof(Begin)) { priority = Priority.First },
                transpiler: new HarmonyMethod(typeof(GridTiming), nameof(MeasureLoop)),
                finalizer: new HarmonyMethod(typeof(GridTiming), nameof(End)) { priority = Priority.Last });
            return true;
        }

        private static IEnumerable<CodeInstruction> MeasureLoop(IEnumerable<CodeInstruction> instructions)
        {
            var count = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Callvirt && instruction.Calls(kill))
                {
                    ++count;
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = typeof(GridTiming).GetMethod(nameof(Release),
                        BindingFlags.Static | BindingFlags.NonPublic);
                }
                yield return instruction;
            }
            if (count != 1) throw new MissingMethodException("Unexpected GridView.Close release loop");
        }

        private static void Begin(GridView __instance, out Batch __state)
        {
            // Suspend outer counters while a child grid is being closed.
            __state = current;
            current = null;
            try
            {
                if (__instance.Grid == null || !(__instance.Grid.ParentItem is StashItemClass)) return;
                var listing = __instance.GetComponentInParent<AddOfferWindow>(true) != null;
                var batch = new Batch
                {
                    Before = ((Dictionary<string, ItemView>)views.GetValue(__instance)).Count,
                    Magnified = __instance.IsMagnified,
                    Span = Plugin.Report?.Timing?.Begin("grid_close", listing ? "listing" : "stash") ?? default
                };
                current = batch;
            }
            catch (Exception error) { Plugin.Warn(error); }
        }

        private static void Release(ItemView view)
        {
            var batch = current;
            if (batch == null) { view.Kill(); return; }
            var start = Stopwatch.GetTimestamp();
            try { view.Kill(); }
            finally
            {
                batch.Ticks += Stopwatch.GetTimestamp() - start;
                batch.Calls++;
            }
        }

        private static void End(Batch __state, Exception __exception)
        {
            var batch = current;
            current = __state;
            if (batch == null) return;
            try
            {
                var ms = (batch.Ticks * 1000d / Stopwatch.Frequency).ToString("F3", CultureInfo.InvariantCulture);
                var status = __exception == null ? "ok" : "exception";
                batch.Span.End($"{status} views={batch.Before} kills={batch.Calls} kill_ms={ms} magnified={batch.Magnified}");
            }
            catch (Exception error) { Plugin.Warn(error); }
        }
    }
}
