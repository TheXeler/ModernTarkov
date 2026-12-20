using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BepInEx.Logging;

namespace ModernTarkovProbe
{
    internal readonly struct TrafficSample
    {
        public readonly DateTime Utc;
        public readonly string Transport;
        public readonly string Target;
        public readonly string Method;
        public readonly string Route;
        public readonly string Outcome;
        public readonly double? DurationMs;
        public readonly long? UploadBytes;
        public readonly long? DownloadBytes;
        public readonly long? SentPackets;
        public readonly long? ReceivedPackets;

        public TrafficSample(DateTime utc, string transport, string target, string method, string route,
            string outcome, double? durationMs, long? uploadBytes, long? downloadBytes, long? sentPackets = null,
            long? receivedPackets = null)
        {
            Utc = utc;
            Transport = transport;
            Target = target;
            Method = method;
            Route = route;
            Outcome = outcome;
            DurationMs = durationMs;
            UploadBytes = uploadBytes;
            DownloadBytes = downloadBytes;
            SentPackets = sentPackets;
            ReceivedPackets = receivedPackets;
        }
    }

    internal sealed class TrafficReport : IDisposable
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private readonly ConcurrentQueue<TrafficSample> pending = new ConcurrentQueue<TrafficSample>();
        private readonly Dictionary<(string Transport, string Target, string Route), Totals> totals =
            new Dictionary<(string, string, string), Totals>();
        private readonly object flushGate = new object();
        private readonly ManualLogSource logger;
        private readonly string summaryPath;
        private readonly StreamWriter log;
        private Timer timer;
        private bool reportDirty;
        private bool writeWarning;
        private bool disposed;
        internal TimingReport Timing { get; private set; }

        internal TrafficReport(string folder, ManualLogSource logger)
        {
            this.logger = logger;
            Directory.CreateDirectory(folder);
            summaryPath = Path.Combine(folder, "summary.log");
            log = new StreamWriter(Path.Combine(folder, "traffic.log"), false, new UTF8Encoding(true));
            log.WriteLine("ModernTarkovProbe | 本地时间 | HTTP 请求体和响应体大小，未知值显示 ? | UDP 为采样区间增量");
            log.Flush();
            reportDirty = true;
        }

        internal void Start() => timer = new Timer(_ => Flush(), null, TimeSpan.Zero, Interval);

        internal void Add(TrafficSample sample) => pending.Enqueue(sample);

        internal void EnableTiming(string folder, int longFrameMs) =>
            Timing = new TimingReport(folder, logger, longFrameMs);

        private void Flush()
        {
            if (!Monitor.TryEnter(flushGate))
                return;

            try
            {
                if (!disposed)
                    FlushSamples();
            }
            finally { Monitor.Exit(flushGate); }
        }

        private void FlushSamples()
        {
            Timing?.Flush();
            try
            {
                FikaTraffic.Sample(this);
                while (pending.TryDequeue(out var sample))
                    WriteSample(sample);

                if (!reportDirty && Timing == null)
                    return;

                log.Flush();
                WriteSummary();
                reportDirty = false;
                writeWarning = false;
            }
            catch (Exception exception)
            {
                if (!writeWarning)
                    logger.LogWarning($"Could not flush traffic report ({exception.GetType().Name}).");
                writeWarning = true;
            }
        }

        private void WriteSample(TrafficSample sample)
        {
            var details = sample.DurationMs.HasValue
                ? FormattableString.Invariant($"{sample.Method} {sample.Route} | 状态={sample.Outcome} | {sample.DurationMs:0.0} ms")
                : $"{sample.Route} | 发包={sample.SentPackets} 收包={sample.ReceivedPackets}";
            log.WriteLine(FormattableString.Invariant(
                $"{sample.Utc.ToLocalTime():HH:mm:ss} [{sample.Transport}] {sample.Target} | {details} | 上传={sample.UploadBytes?.ToString(Invariant) ?? "?"} B 下载={sample.DownloadBytes?.ToString(Invariant) ?? "?"} B"));

            var key = (sample.Transport, sample.Target, sample.Route);
            if (!totals.TryGetValue(key, out var row))
                totals.Add(key, row = new Totals());
            row.Add(sample);
            reportDirty = true;
        }

        private void WriteSummary()
        {
            var summary = new StringBuilder();
            summary.AppendLine($"ModernTarkovProbe | 会话累计 | 更新于 {DateTime.Now:HH:mm:ss}");
            Timing?.AppendSummary(summary);
            summary.AppendLine("网络流量（按已知字节数排序，HTTP 仅计包体，Unity HTTP 耗时含完成通知派发等待）");
            foreach (var entry in totals.OrderByDescending(x => x.Value.UploadBytes + x.Value.DownloadBytes)
                         .ThenByDescending(x => x.Value.Requests))
            {
                var key = entry.Key;
                var row = entry.Value;
                var details = row.Requests > 0
                    ? FormattableString.Invariant($"请求={row.Requests} 错误={row.Errors} | 平均={row.TotalMs / row.Requests:0.0} ms 最慢={row.MaxMs:0.0} ms | 未知上传/下载={row.UnknownUpload}/{row.UnknownDownload}")
                    : $"发包={row.SentPackets} 收包={row.ReceivedPackets}";
                summary.AppendLine($"[{key.Transport}] {key.Target} {key.Route} | 上传={row.UploadBytes} B 下载={row.DownloadBytes} B | {details}");
            }

            var temporary = summaryPath + ".tmp";
            File.WriteAllText(temporary, summary.ToString());
            if (File.Exists(summaryPath))
                File.Replace(temporary, summaryPath, null);
            else
                File.Move(temporary, summaryPath);
        }

        public void Dispose()
        {
            timer?.Dispose();
            lock (flushGate)
            {
                if (disposed)
                    return;

                Timing?.FinishWindow();
                FlushSamples();
                disposed = true;
                Timing?.Dispose();
                log.Dispose();
            }
        }

        private sealed class Totals
        {
            public long UploadBytes, DownloadBytes, Requests, Errors, SentPackets, ReceivedPackets;
            public long UnknownUpload, UnknownDownload;
            public double TotalMs, MaxMs;

            public void Add(TrafficSample sample)
            {
                UploadBytes += sample.UploadBytes ?? 0;
                DownloadBytes += sample.DownloadBytes ?? 0;
                SentPackets += sample.SentPackets ?? 0;
                ReceivedPackets += sample.ReceivedPackets ?? 0;
                if (!sample.DurationMs.HasValue)
                    return;

                Requests++;
                if (sample.Outcome != "unavailable" &&
                    (!int.TryParse(sample.Outcome, out var status) || status >= 400))
                    Errors++;
                if (!sample.UploadBytes.HasValue)
                    UnknownUpload++;
                if (!sample.DownloadBytes.HasValue)
                    UnknownDownload++;
                TotalMs += sample.DurationMs.Value;
                MaxMs = Math.Max(MaxMs, sample.DurationMs.Value);
            }
        }
    }
}
