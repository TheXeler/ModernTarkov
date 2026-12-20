using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using HarmonyLib;

namespace ModernTarkovProbe
{
    internal static class FikaTraffic
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<object, Counters> Managers = new Dictionary<object, Counters>();
        private static FieldInfo enabled;
        private static FieldInfo statistics;
        private static PropertyInfo bytesSent;
        private static PropertyInfo bytesReceived;
        private static PropertyInfo packetsSent;
        private static PropertyInfo packetsReceived;

        internal static bool Install(Harmony harmony)
        {
            var manager = AccessTools.TypeByName("LiteNetLib.LiteNetManager");
            if (manager == null || manager.Assembly.GetName().Name != "Fika.Core")
                return false;

            enabled = AccessTools.Field(manager, "EnableStatistics");
            statistics = AccessTools.Field(manager, "Statistics");
            var statsType = statistics?.FieldType ?? throw new MissingFieldException(manager.FullName, "Statistics");
            bytesSent = AccessTools.Property(statsType, "BytesSent");
            bytesReceived = AccessTools.Property(statsType, "BytesReceived");
            packetsSent = AccessTools.Property(statsType, "PacketsSent");
            packetsReceived = AccessTools.Property(statsType, "PacketsReceived");
            var start = AccessTools.DeclaredMethod(manager, "Start",
                new[] { typeof(IPAddress), typeof(IPAddress), typeof(int), typeof(bool) });
            var stop = AccessTools.DeclaredMethod(manager, "Stop", new[] { typeof(bool) });
            if (enabled == null || bytesSent == null || bytesReceived == null || packetsSent == null ||
                packetsReceived == null || start == null || stop == null)
                throw new MissingMemberException("Fika traffic counters or socket lifecycle methods are unavailable.");

            harmony.Patch(stop, postfix: new HarmonyMethod(typeof(FikaTraffic), nameof(AfterStop)));
            harmony.Patch(start, new HarmonyMethod(typeof(FikaTraffic), nameof(BeforeStart)),
                new HarmonyMethod(typeof(FikaTraffic), nameof(AfterStart)));
            return true;
        }

        private static void BeforeStart(object __instance)
        {
            try { enabled.SetValue(__instance, true); }
            catch (Exception exception) { Plugin.Warn(exception); }
        }

        private static void AfterStart(object __instance, bool __result)
        {
            if (!__result)
                return;

            try
            {
                lock (Gate)
                {
                    if (!Managers.ContainsKey(__instance))
                        Managers.Add(__instance, Read(__instance));
                }
            }
            catch (Exception exception) { Plugin.Warn(exception); }
        }

        private static void AfterStop(object __instance)
        {
            try
            {
                lock (Gate)
                {
                    if (!Managers.TryGetValue(__instance, out var before))
                        return;

                    Managers.Remove(__instance);
                    Record(Plugin.Report, before, Read(__instance));
                }
            }
            catch (Exception exception) { Plugin.Warn(exception); }
        }

        internal static void Sample(TrafficReport report)
        {
            lock (Gate)
            {
                // Copy the keys so updating the snapshots works on Unity's Mono runtime.
                foreach (var manager in new List<object>(Managers.Keys))
                {
                    try
                    {
                        var after = Read(manager);
                        Record(report, Managers[manager], after);
                        Managers[manager] = after;
                    }
                    catch (Exception exception) { Plugin.Warn(exception); }
                }
            }
        }

        internal static void Clear()
        {
            lock (Gate)
                Managers.Clear();
        }

        private static Counters Read(object manager)
        {
            var stats = statistics.GetValue(manager);
            return new Counters((long)bytesSent.GetValue(stats), (long)bytesReceived.GetValue(stats),
                (long)packetsSent.GetValue(stats), (long)packetsReceived.GetValue(stats));
        }

        private static void Record(TrafficReport report, Counters before, Counters after)
        {
            var sent = Delta(before.BytesSent, after.BytesSent);
            var received = Delta(before.BytesReceived, after.BytesReceived);
            var tx = Delta(before.PacketsSent, after.PacketsSent);
            var rx = Delta(before.PacketsReceived, after.PacketsReceived);
            if (sent != 0 || received != 0 || tx != 0 || rx != 0)
                report?.Add(new TrafficSample(DateTime.UtcNow, "Fika UDP", "peer", "", "fika/udp", "", null,
                    sent, received, tx, rx));
        }

        private static long Delta(long before, long after) => after >= before ? after - before : after;

        private readonly struct Counters
        {
            public readonly long BytesSent;
            public readonly long BytesReceived;
            public readonly long PacketsSent;
            public readonly long PacketsReceived;

            public Counters(long bytesSent, long bytesReceived, long packetsSent, long packetsReceived)
            {
                BytesSent = bytesSent;
                BytesReceived = bytesReceived;
                PacketsSent = packetsSent;
                PacketsReceived = packetsReceived;
            }
        }
    }
}
