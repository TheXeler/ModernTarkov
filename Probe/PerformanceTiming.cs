using System;
using System.Diagnostics;
using UnityEngine.SceneManagement;

namespace ModernTarkovProbe
{
    /// <summary>Use a scope to time an operation, including awaits inside the scope.</summary>
    public static class ProbeTimer
    {
        public static IDisposable Measure(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Provide an operation name.", nameof(name));
            var label = name.Length > 120 ? name.Substring(0, 120) : name;
            return new Scope(Plugin.Report?.Timing?.Begin("custom", label.Replace('\r', ' ').Replace('\n', ' ')) ?? default);
        }

        private sealed class Scope : IDisposable
        {
            private readonly TimingSpan span;
            private int ended;
            internal Scope(TimingSpan span) => this.span = span;
            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref ended, 1) == 0)
                    span.End("end");
            }
        }
    }

    internal sealed class PerformanceTiming : IDisposable
    {
        private readonly TimingReport timing;
        private TimingSpan firstFrame;
        private TimingSpan sceneFrame;

        internal PerformanceTiming(TimingReport timing)
        {
            this.timing = timing;
            firstFrame = timing.Begin("startup", "ProbeAwakeToLateUpdate");
            SceneManager.activeSceneChanged += SceneChanged;
        }

        private void SceneChanged(Scene previous, Scene next)
        {
            sceneFrame.End("superseded");
            sceneFrame = timing.Begin("scene", $"{previous.name} -> {next.name}");
        }

        internal void LateUpdate()
        {
            if (firstFrame.IsActive)
            {
                firstFrame.End("first_late_update");
                firstFrame = default;
            }
            if (sceneFrame.IsActive)
            {
                sceneFrame.End("first_late_update");
                sceneFrame = default;
            }
        }

        public void Dispose()
        {
            SceneManager.activeSceneChanged -= SceneChanged;
            firstFrame.End("shutdown");
            sceneFrame.End("shutdown");
        }
    }

    // Sample process counters on the writer thread. Avoid per-frame Process queries.
    internal sealed class ProcessSampler : IDisposable
    {
        private Process process;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private double previousCpu;
        private int previousGc = GC.CollectionCount(0);
        private bool unavailable;

        internal string Sample()
        {
            if (unavailable) return null;
            try
            {
                if (process == null)
                {
                    process = Process.GetCurrentProcess();
                    previousCpu = process.TotalProcessorTime.TotalMilliseconds;
                    clock.Restart();
                    return null;
                }
                if (clock.ElapsedMilliseconds < 1000) return null;
                process.Refresh();
                var cpu = process.TotalProcessorTime.TotalMilliseconds;
                var seconds = clock.Elapsed.TotalSeconds;
                clock.Restart();
                var percent = (cpu - previousCpu) / (seconds * 10 * Environment.ProcessorCount);
                previousCpu = cpu;
                var gc = GC.CollectionCount(0);
                var count = gc - previousGc;
                previousGc = gc;
                return FormattableString.Invariant(
                    $"{DateTime.Now:HH:mm:ss} [process] 过去 {seconds:0.0} s | CPU={percent:0.0}% | 工作集={process.WorkingSet64 / 1048576d:0.0} MiB | 托管堆={GC.GetTotalMemory(false) / 1048576d:0.0} MiB | GC0={count}");
            }
            catch (Exception error)
            {
                unavailable = true;
                return $"{DateTime.Now:HH:mm:ss} [process] 进程采样不可用 {error.GetType().Name}";
            }
        }

        public void Dispose() => process?.Dispose();
    }
}
