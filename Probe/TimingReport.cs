using System.Threading;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using UnityEngine;

namespace ModernTarkovProbe
{
    internal readonly struct TimingStamp
    {
        internal readonly long Ticks;
        internal readonly int Thread;
        internal readonly int? Frame;

        internal TimingStamp(long ticks, int thread, int? frame)
        {
            Ticks = ticks;
            Thread = thread;
            Frame = frame;
        }
    }

    internal readonly struct TimingSpan
    {
        private readonly TimingReport report;
        private readonly string eventName;
        private readonly string subject;
        private readonly TimingStamp start;
        private readonly long? id;
        private readonly long? questBatchId;

        internal TimingSpan(TimingReport report, string eventName, string subject, TimingStamp start, long? id, long? questBatchId)
        {
            this.report = report;
            this.eventName = eventName;
            this.subject = subject;
            this.start = start;
            this.id = id;
            this.questBatchId = questBatchId;
        }

        internal bool IsActive => report != null;

        internal void End(string outcome, TimingStamp? end = null, long? completedBatchId = null)
        {
            report?.AddSpan(eventName, subject, start, end ?? report.Stamp(), outcome, id, questBatchId ?? completedBatchId);
        }
    }

    internal sealed class TimingReport : IDisposable
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private readonly DateTime originUtc = DateTime.UtcNow;
        private readonly long originTicks = Stopwatch.GetTimestamp();
        private readonly int mainThread = Environment.CurrentManagedThreadId;
        private readonly double longFrameMs;
        private readonly ManualLogSource logger;
        private readonly StreamWriter log;
        private readonly ProcessSampler process = new ProcessSampler();
        private readonly ConcurrentQueue<Row> pending = new ConcurrentQueue<Row>();
        private TimingStamp lastFrame;
        private TimingStamp windowStart;
        private readonly List<double> intervals = new List<double>(240);
        private readonly Dictionary<string, Metric> metrics = new Dictionary<string, Metric>();
        private long totalFrames, totalLongFrames;
        private double totalFrameMs, worstFrame;
        private int lastGc = GC.CollectionCount(0);
        private int longFrames;
        private long nextId;
        private bool writeWarning;

        internal TimingReport(string folder, ManualLogSource logger, double longFrameMs)
        {
            this.logger = logger;
            this.longFrameMs = longFrameMs;
            log = new StreamWriter(Path.Combine(folder, "timing.log"), false, new UTF8Encoding(true));
            log.WriteLine($"ModernTarkovProbe | 本地开始时间 | 长帧阈值 {longFrameMs} ms | 主线程 {mainThread} | 嵌套耗时包含子调用");
            log.Flush();
        }

        internal long NextHttpId() => Interlocked.Increment(ref nextId);

        internal TimingStamp Stamp()
        {
            var now = Stopwatch.GetTimestamp();
            var thread = Environment.CurrentManagedThreadId;
            return new TimingStamp(now, thread, thread == mainThread ? Time.frameCount : (int?)null);
        }

        internal TimingSpan Begin(string eventName, string subject, long? id = null) =>
            new TimingSpan(this, eventName, subject, Stamp(), id, id.HasValue ? null : QuestTiming.CurrentBatchId);

        internal void AddSpan(string eventName, string subject, TimingStamp start, TimingStamp end, string outcome,
            long? id = null, long? questBatchId = null) => pending.Enqueue(new Row
            {
                Event = eventName, Subject = subject, Start = start, End = end, Outcome = outcome, Id = id,
                QuestBatchId = questBatchId
            });

        internal void SampleFrame()
        {
            var now = Stamp();
            if (lastFrame.Frame == now.Frame)
                return;
            if (!lastFrame.Frame.HasValue)
            {
                lastFrame = windowStart = now;
                return;
            }

            var frameMs = Milliseconds(lastFrame.Ticks, now.Ticks);
            intervals.Add(frameMs);
            var gc = GC.CollectionCount(0);
            if (frameMs >= longFrameMs)
            {
                AddSpan("long_frame", "LateUpdate", lastFrame, now, $"GC0={gc - lastGc}");
                longFrames++;
            }
            lastGc = gc;
            lastFrame = now;

            var windowMs = Milliseconds(windowStart.Ticks, now.Ticks);
            if (windowMs < 1000)
                return;

            FinishWindow();
        }

        internal void FinishWindow()
        {
            if (intervals.Count == 0) return;
            var now = lastFrame;
            pending.Enqueue(new Row
            {
                Event = "frame_window", Subject = "LateUpdate", Start = windowStart, End = now,
                Intervals = intervals.ToArray(), LongFrames = longFrames
            });
            windowStart = now;
            intervals.Clear();
            longFrames = 0;
        }

        private static double Milliseconds(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

        internal void Flush()
        {
            try
            {
                while (pending.TryDequeue(out var row))
                {
                    var offset = Milliseconds(originTicks, row.Start.Ticks);
                    var duration = Milliseconds(row.Start.Ticks, row.End.Ticks);
                    var local = originUtc.AddTicks((long)(offset * TimeSpan.TicksPerMillisecond)).ToLocalTime();
                    var line = new StringBuilder(local.ToString("HH:mm:ss", Invariant));
                    line.AppendFormat(Invariant, " [{0}] {1} | {2:0.000} ms | t={3:0.000} ms", row.Event, row.Subject, duration, offset);
                    if (row.Start.Frame.HasValue || row.End.Frame.HasValue)
                        line.Append($" | 帧={row.Start.Frame}->{row.End.Frame}");
                    line.Append($" | 线程={row.Start.Thread}->{row.End.Thread}");
                    if (row.Id.HasValue) line.Append($" | HTTP#{row.Id}");
                    if (row.QuestBatchId.HasValue) line.Append($" | 任务批次={row.QuestBatchId}");
                    if (!string.IsNullOrEmpty(row.Outcome)) line.Append(" | ").Append(row.Outcome);
                    if (row.Intervals != null)
                    {
                        var values = row.Intervals;
                        Array.Sort(values);
                        double Percentile(double fraction) => values[(int)Math.Ceiling(fraction * values.Length) - 1];
                        line.AppendFormat(Invariant,
                            " | {0} 帧 | FPS={1:0.0} | P50={2:0.00} ms | P95={3:0.00} ms | P99={4:0.00} ms | 最慢={5:0.00} ms | 长帧={6}",
                            values.Length, values.Length * 1000d / duration, Percentile(.50), Percentile(.95),
                            Percentile(.99), values[values.Length - 1], row.LongFrames);
                        totalFrames += values.Length;
                        totalFrameMs += duration;
                        totalLongFrames += row.LongFrames;
                        worstFrame = Math.Max(worstFrame, values[values.Length - 1]);
                    }
                    else
                    {
                        var label = row.Event == "custom" || row.Event == "http_response"
                            ? row.Subject : row.Subject.Split(' ')[0];
                        var key = row.Event + " " + label;
                        if (metrics.Count >= 512 && !metrics.ContainsKey(key)) key = "other";
                        if (!metrics.TryGetValue(key, out var metric))
                            metrics.Add(key, metric = new Metric());
                        metric.Count++;
                        metric.Total += duration;
                        if (duration >= metric.Max)
                        {
                            metric.Max = duration;
                            metric.When = local;
                        }
                    }
                    log.WriteLine(line);
                }
                var sample = process.Sample();
                if (sample != null) log.WriteLine(sample);
                log.Flush();
                writeWarning = false;
            }
            catch (Exception exception)
            {
                if (!writeWarning)
                    logger.LogWarning($"Could not flush timing report ({exception.GetType().Name}).");
                writeWarning = true;
            }
        }

        internal void AppendSummary(StringBuilder summary)
        {
            if (totalFrameMs > 0)
                summary.AppendLine(FormattableString.Invariant(
                    $"[帧率] 平均 {totalFrames * 1000d / totalFrameMs:0.0} FPS | 共 {totalFrames} 帧 | 长帧 {totalLongFrames} 次 (≥{longFrameMs} ms) | 最慢 {worstFrame:0.00} ms"));
            summary.AppendLine("耗时排行（按单次峰值，含异步等待及嵌套调用）");
            foreach (var pair in metrics.OrderByDescending(pair => pair.Value.Max).Take(20))
            {
                var m = pair.Value;
                summary.AppendLine(FormattableString.Invariant(
                    $"[{m.When:HH:mm:ss}] {pair.Key} | {m.Count} 次 | 平均 {m.Total / m.Count:0.00} ms | 最慢 {m.Max:0.00} ms"));
            }
            summary.AppendLine();
        }

        private sealed class Metric
        {
            internal long Count;
            internal double Total, Max;
            internal DateTime When;
        }

        public void Dispose()
        {
            process.Dispose();
            log.Dispose();
        }

        private struct Row
        {
            internal TimingStamp Start, End;
            internal string Event, Subject, Outcome;
            internal long? Id, QuestBatchId;
            internal int LongFrames;
            internal double[] Intervals;
        }
    }
}
