using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Scripting;

namespace ModernTarkov
{
    internal static class MemoryCleanup
    {
        private const ulong MiB = 1024 * 1024;
        private const float NormalCooldownSeconds = 600f;
        private static ManualLogSource log;
        private static int mainThread;
        private static ulong budget;
        private static bool incremental;
        private static bool pending;
        private static int lastSliceFrame = -1;
        private static bool moreWork;
        private static long started;
        private static long beforeBytes;
        private static int slices;
        private static double longestSliceMs;
        private static bool vramCleanerDeferred;

        internal static void Install(ConfigFile config, ManualLogSource logger)
        {
            log = logger;
            mainThread = Environment.CurrentManagedThreadId;
            if (config.Bind("Memory", "IncrementalCleanup", true,
                    "Use Unity incremental GC for EFT's explicit cleanup when the runtime supports it.").Value)
            {
                var milliseconds = config.Bind("Memory", "IncrementalBudgetMilliseconds", 2,
                    new ConfigDescription("Target time for an explicit GC slice per frame.",
                        new AcceptableValueRange<int>(1, 10))).Value;
                budget = (ulong)milliseconds * 1_000_000;

                Patch("memory-sampling", () => new[] {
                    PatchMethod(typeof(MemoryControllerClass), nameof(MemoryControllerClass.GetTotalAllocatedMemoryGB),
                        prefix: nameof(ReadManagedMemory)) });

                if (GarbageCollector.isIncremental)
                {
                    incremental = Patch("incremental-cleanup", () =>
                    {
                        var collect = PatchMethod(typeof(MemoryControllerClass), nameof(MemoryControllerClass.Collect),
                            new[] { typeof(int), typeof(GCCollectionMode), typeof(bool), typeof(bool), typeof(bool) },
                            prefix: nameof(DeferCollection), finalizer: nameof(ObserveOriginalCollection));
                        var mode = PatchMethod(typeof(MemoryControllerClass), "set_GCEnabled", prefix: nameof(KeepGcEnabled));
                        var asyncMethod = RequiredMethod(typeof(MemoryControllerClass), nameof(MemoryControllerClass.CollectAsync));
                        var stateMachine = asyncMethod.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
                        return new[] { collect, mode, PatchMethod(stateMachine, "MoveNext", transpiler: nameof(LimitIncrementalCalls)) };
                    });
                    if (incremental)
                    {
                        Patch("spt-incremental-budget", () => new[] { PatchMethod(AccessTools.TypeByName(
                            "SPT.Custom.Patches.MemoryCollectionPatch"), "PatchPostfix", transpiler: nameof(LimitIncrementalCalls)) });
                        var vramCleaner = AccessTools.TypeByName("SPTVRAMCleaner.Patches.VRAMCleaner");
                        if (vramCleaner != null)
                            Patch("vram-cleaner-gc", () => new[] { PatchMethod(vramCleaner, "Postfix",
                                transpiler: nameof(DeferVramCleanerGc)) });

                        log.LogInfo($"Incremental cleanup enabled with a {milliseconds} ms slice budget.");
                    }
                }
                else
                {
                    log.LogInfo("Unity incremental GC is unavailable. EFT uses its original collection schedule.");
                }
            }

            if (config.Bind("Memory", "SkipAutomaticWorkingSetTrim", true,
                    "Skip EFT's automatic Windows working set trim while physical memory is available.").Value)
            {
                Patch("working-set", () => new[] { PatchMethod(typeof(MemoryControllerClass),
                    nameof(MemoryControllerClass.EmptyWorkingSet), prefix: nameof(AllowWorkingSetTrim)) });
            }
        }

        private static MethodInfo RequiredMethod(Type type, string name, Type[] parameters = null) =>
            (type == null ? null : AccessTools.DeclaredMethod(type, name, parameters)) ??
            throw new MissingMethodException(type?.FullName, name);

        private static (MethodInfo Target, string Prefix, string Transpiler, string Finalizer) PatchMethod(
            Type type, string name, Type[] parameters = null, string prefix = null, string transpiler = null,
            string finalizer = null) => (RequiredMethod(type, name, parameters), prefix, transpiler, finalizer);

        private static bool Patch(string name,
            Func<(MethodInfo Target, string Prefix, string Transpiler, string Finalizer)[]> methods)
        {
            var harmony = new Harmony(Plugin.PluginId + "." + name);
            try
            {
                foreach (var method in methods())
                    harmony.Patch(method.Target, Hook(method.Prefix), transpiler: Hook(method.Transpiler),
                        finalizer: Hook(method.Finalizer));
                return true;
            }
            catch (Exception exception)
            {
                harmony.UnpatchSelf();
                log.LogWarning($"Could not enable {name}: {exception.Message}");
                return false;
            }
        }

        private static HarmonyMethod Hook(string name) =>
            name == null ? null : new HarmonyMethod(typeof(MemoryCleanup), name);

        private static bool ReadManagedMemory(ref float __result)
        {
            __result = GC.GetTotalMemory(false) / (float)MiB;
            return false;
        }

        private static bool OnMainThread => Environment.CurrentManagedThreadId == mainThread;

        private static bool CanSchedule => incremental && OnMainThread &&
            GarbageCollector.GCMode != GarbageCollector.Mode.Disabled;

        private static bool KeepGcEnabled(bool __0) => __0 || !CanSchedule;

        private static bool DeferCollection(bool __4, ref float __result, ref float ___Float_1, out long __state)
        {
            __state = 0;
            if (!CanSchedule || (__4 && UnderMemoryPressure()))
            {
                __state = Stopwatch.GetTimestamp();
                return true;
            }

            // The supported build discards this reclaimed-memory result at every EFT call site.
            __result = 0;
            float now = Time.time;
            if (__4 || now >= ___Float_1 + NormalCooldownSeconds)
            {
                ___Float_1 = now;
                Schedule();
            }
            return false;
        }

        private static void ObserveOriginalCollection(long __state, Exception __exception)
        {
            if (__state == 0)
                return;

            var elapsed = ElapsedMs(__state);
            if (elapsed >= 50 || __exception != null)
                log.LogInfo($"{DateTime.UtcNow:O} Original EFT GC {elapsed:F1} ms, outcome {(__exception == null ? "completed" : "exception")}.");
        }

        private static bool AllowWorkingSetTrim() => !OnMainThread || UnderMemoryPressure();

        private static void Schedule()
        {
            if (pending)
                return;

            pending = true;
            started = Stopwatch.GetTimestamp();
            beforeBytes = GC.GetTotalMemory(false);
            slices = 0;
            longestSliceMs = 0;
        }

        internal static void Advance()
        {
            if (pending && CanSchedule)
                RunSlice();
        }

        private static bool RunSlice()
        {
            int frame = Time.frameCount;
            if (lastSliceFrame == frame)
                return pending || moreWork;

            lastSliceFrame = frame;
            var start = Stopwatch.GetTimestamp();
            try
            {
                moreWork = GarbageCollector.CollectIncremental(budget);
            }
            catch (Exception exception)
            {
                incremental = pending = moreWork = false;
                log.LogWarning($"Incremental GC failed. Restored EFT collection behavior: {exception.Message}");
                return false;
            }

            slices++;
            longestSliceMs = Math.Max(longestSliceMs, ElapsedMs(start));
            if (!moreWork)
            {
                pending = false;
                var afterMiB = GC.GetTotalMemory(false) / (double)MiB;
                log.LogInfo($"{DateTime.UtcNow:O} Incremental GC completed in {slices} slices over {ElapsedMs(started):F1} ms, " +
                            $"longest slice {longestSliceMs:F2} ms, managed memory {beforeBytes / (double)MiB:F1} -> {afterMiB:F1} MiB.");
            }
            return moreWork;
        }

        private static double ElapsedMs(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

        private static IEnumerable<CodeInstruction> LimitIncrementalCalls(IEnumerable<CodeInstruction> code) =>
            ReplaceCall(code, RequiredMethod(typeof(GarbageCollector), nameof(GarbageCollector.CollectIncremental)),
                nameof(CollectWithBudget));

        private static bool CollectWithBudget(ulong originalBudget)
        {
            if (!CanSchedule)
                return GarbageCollector.CollectIncremental(originalBudget);

            Schedule();
            return RunSlice();
        }

        private static IEnumerable<CodeInstruction> DeferVramCleanerGc(IEnumerable<CodeInstruction> code) =>
            ReplaceCall(ReplaceCall(code, RequiredMethod(typeof(GC), nameof(GC.Collect), Type.EmptyTypes),
                    nameof(CollectFromVramCleaner)),
                RequiredMethod(typeof(GC), nameof(GC.WaitForPendingFinalizers)), nameof(WaitFromVramCleaner));

        private static void CollectFromVramCleaner()
        {
            vramCleanerDeferred = CanSchedule && !UnderMemoryPressure();
            if (vramCleanerDeferred)
                Schedule();
            else
                GC.Collect();
        }

        private static void WaitFromVramCleaner()
        {
            if (!vramCleanerDeferred)
                GC.WaitForPendingFinalizers();
            vramCleanerDeferred = false;
        }

        private static IEnumerable<CodeInstruction> ReplaceCall(IEnumerable<CodeInstruction> code, MethodInfo original,
            string replacement)
        {
            var target = RequiredMethod(typeof(MemoryCleanup), replacement);
            var matches = 0;
            foreach (var instruction in code)
            {
                if (instruction.Calls(original))
                {
                    instruction.operand = target;
                    matches++;
                }
                yield return instruction;
            }

            if (matches != 1)
                throw new InvalidOperationException($"Expected one call to {original}, found {matches}.");
        }

        private static bool UnderMemoryPressure()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                return true;

            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return !GlobalMemoryStatusEx(ref status) || status.Load >= 95 || status.AvailableCommit < 512 * MiB;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            internal uint Length, Load;
            internal ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit;
            internal ulong TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }
    }
}
