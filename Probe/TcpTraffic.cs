using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BepInEx.Logging;

namespace ModernTarkovProbe
{
    internal sealed class TcpTraffic : IDisposable
    {
        private const uint AccessDenied = 5;
        private const uint InsufficientBuffer = 122;
        private const int MaxTableBytes = 16 * 1024 * 1024;
        private const int OwnerPidConnections = 4;
        private const int DataStats = 1;
        private const int PollMilliseconds = 250;
        private const uint Established = 5;
        private const uint LastAck = 10;

        private readonly int pid;
        private readonly ManualLogSource logger;
        private readonly string folder;
        private readonly object gate = new object();
        private readonly List<Connection> connections = new List<Connection>();
        private readonly Dictionary<(bool V6, TcpEndpoints Endpoints), Connection> active =
            new Dictionary<(bool, TcpEndpoints), Connection>();
        private readonly Stopwatch sinceWrite = Stopwatch.StartNew();
        private readonly Timer timer;
        private IntPtr table;
        private int tableSize;
        private int generation;
        private bool disposed;
        private string unavailable;
        private bool reportWarning;

        internal TcpTraffic(string folder, ManualLogSource logger)
        {
            this.folder = folder;
            this.logger = logger;
            using (var process = Process.GetCurrentProcess())
                pid = process.Id;
            timer = new Timer(_ => Poll(), null, 0, PollMilliseconds);
        }

        private void Poll()
        {
            if (!Monitor.TryEnter(gate))
                return;
            try
            {
                if (disposed)
                    return;
                Sample();
                if (sinceWrite.ElapsedMilliseconds >= 5000)
                    TryWriteReport();
            }
            catch (Exception exception) { StopWithWarning(exception.GetType().Name); }
            finally { Monitor.Exit(gate); }
        }

        private void Sample()
        {
            if (unavailable != null)
                return;
            generation++;
            var readV4 = ReadTable(false);
            var readV6 = ReadTable(true);
            foreach (var key in active.Where(entry => entry.Value.Generation != generation &&
                         (entry.Key.V6 ? readV6 : readV4)).Select(entry => entry.Key).ToArray())
                active.Remove(key);
        }

        private bool ReadTable(bool v6)
        {
            if (unavailable != null)
                return false;
            var size = tableSize;
            var family = v6 ? 23 : 2;
            var status = GetExtendedTcpTable(table, ref size, false, family, OwnerPidConnections, 0);
            // A connection can appear between the sizing and read calls. Mono on Windows
            // cannot reliably reallocate a null HGLOBAL on the very first sample.
            for (int attempt = 0; status == InsufficientBuffer && attempt < 3; attempt++)
            {
                if (size < sizeof(uint) || size > MaxTableBytes)
                {
                    StopWithWarning($"Invalid TCP table size {size}");
                    return false;
                }
                var capacity = Math.Min(MaxTableBytes, Math.Max(size, tableSize) + 4096);
                if (capacity > tableSize)
                {
                    var replacement = Marshal.AllocHGlobal(capacity);
                    if (table != IntPtr.Zero) Marshal.FreeHGlobal(table);
                    table = replacement;
                    tableSize = capacity;
                }
                size = tableSize;
                status = GetExtendedTcpTable(table, ref size, false, family, OwnerPidConnections, 0);
            }
            if (status != 0 || table == IntPtr.Zero)
                return false;

            var count = Marshal.ReadInt32(table);
            var stride = v6 ? 56 : 24;
            if (size < sizeof(uint) || size > tableSize || count < 0 || count > (size - sizeof(uint)) / stride)
            {
                StopWithWarning($"Invalid TCP table rows {count} for {size} bytes");
                return false;
            }
            for (var index = 0; index < count && unavailable == null; index++)
            {
                var row = IntPtr.Add(table, sizeof(uint) + index * stride);
                if (Marshal.ReadInt32(row, stride - sizeof(uint)) != pid)
                    continue;
                if (v6)
                {
                    var endpoints = Marshal.PtrToStructure<TcpEndpoints>(row);
                    var native = new TcpRow6 { State = (uint)Marshal.ReadInt32(row, 48), Endpoints = endpoints };
                    Observe((true, endpoints), native.State,
                        enable => SetPerTcp6ConnectionEStats(ref native, DataStats, ref enable, 0, 1, 0),
                        () => GetPerTcp6ConnectionEStats(ref native, DataStats, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0,
                            out var values, 0, StatsSize) == 0 ? values : (TcpStats?)null);
                }
                else
                {
                    var native = Marshal.PtrToStructure<TcpRow4>(row);
                    var endpoints = new TcpEndpoints
                    {
                        Local = new Address6 { A = native.LocalAddress },
                        LocalPort = native.LocalPort,
                        Remote = new Address6 { A = native.RemoteAddress },
                        RemotePort = native.RemotePort
                    };
                    Observe((false, endpoints), native.State,
                        enable => SetPerTcpConnectionEStats(ref native, DataStats, ref enable, 0, 1, 0),
                        () => GetPerTcpConnectionEStats(ref native, DataStats, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0,
                            out var values, 0, StatsSize) == 0 ? values : (TcpStats?)null);
                }
            }
            return true;
        }

        private void Observe((bool V6, TcpEndpoints Endpoints) key, uint state,
            Func<byte, uint> setCollection, Func<TcpStats?> read)
        {
            if (state < Established || state > LastAck)
                return;
            if (!active.TryGetValue(key, out var connection))
            {
                var status = setCollection(1);
                if (status == AccessDenied)
                    StopWithWarning("Windows TCP statistics require an elevated game process");
                if (status != 0)
                    return;
                var target = key.V6
                    ? new IPAddress(key.Endpoints.Remote.ToBytes(), key.Endpoints.RemoteScope)
                    : new IPAddress(key.Endpoints.Remote.A);
                connection = new Connection(connections.Count + 1, key.V6,
                    IPAddress.IsLoopback(target.IsIPv4MappedToIPv6 ? target.MapToIPv4() : target),
                    (ushort)IPAddress.NetworkToHostOrder((short)key.Endpoints.RemotePort));
                active.Add(key, connection);
                connections.Add(connection);
            }
            connection.Generation = generation;
            if (read() is TcpStats current)
                connection.Update(current);
        }

        private void StopWithWarning(string reason)
        {
            if (unavailable != null)
                return;
            unavailable = reason;
            logger.LogWarning($"TCP traffic sampling unavailable: {reason}.");
        }

        private void TryWriteReport()
        {
            sinceWrite.Restart();
            try
            {
                WriteReport();
                reportWarning = false;
            }
            catch (IOException exception)
            {
                if (!reportWarning)
                    logger.LogWarning($"Could not write TCP traffic report ({exception.GetType().Name}).");
                reportWarning = true;
            }
        }

        private void WriteReport()
        {
            var details = new StringBuilder($"ModernTarkovProbe | TCP 连接累计 | {DateTime.Now:HH:mm:ss}\r\n");
            ulong up = 0, down = 0, minUp = 0, minDown = 0;
            foreach (var connection in connections)
            {
                var minimumHeader = connection.V6 ? 60UL : 40UL;
                var sent = connection.SegmentsOut * minimumHeader;
                var received = connection.SegmentsIn * minimumHeader;
                up += connection.BytesOut;
                down += connection.BytesIn;
                minUp += sent;
                minDown += received;
                details.AppendLine($"[TCP#{connection.Id}] IPv{(connection.V6 ? 6 : 4)} {(connection.Loopback ? "loopback" : "non-loopback")} 端口={connection.Port} | 上传={connection.BytesOut} B 下载={connection.BytesIn} B | 发送段={connection.SegmentsOut} 接收段={connection.SegmentsIn} | 最小头部={sent}/{received} B");
            }
            Write("tcp-connections.log", details.ToString());
            var status = unavailable ?? (connections.Count == 0 ? "等待连接" : "采样中");
            Write("tcp-summary.log",
                $"Windows TCP 统计 | {DateTime.Now:HH:mm:ss} | {status} | {connections.Count} 个连接\r\n" +
                $"TCP 载荷 | 上传={up} B 下载={down} B\r\n" +
                $"IP 和 TCP 头部下限估算 | 上传={minUp} B 下载={minDown} B\r\n" +
                $"载荷与最小头部合计 | 上传={up + minUp} B 下载={down + minDown} B\r\n" +
                "TCP 载荷包含 HTTP 头和 TLS 开销。每段按 IPv4 40 B、IPv6 60 B 估算，不含可选头和链路层。\r\n" +
                "采样前及两次采样之间结束的短连接可能漏计。\r\n");
        }

        private void Write(string name, string content)
        {
            var path = Path.Combine(folder, name);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, content);
            if (File.Exists(path))
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }

        public void Dispose()
        {
            timer.Dispose();
            lock (gate)
            {
                if (disposed)
                    return;
                try { Sample(); TryWriteReport(); }
                catch (Exception exception) { StopWithWarning(exception.GetType().Name); }
                finally
                {
                    Marshal.FreeHGlobal(table);
                    disposed = true;
                }
            }
        }

        private sealed class Connection
        {
            internal readonly int Id;
            internal readonly bool V6;
            internal readonly bool Loopback;
            internal readonly ushort Port;
            internal int Generation;
            internal ulong BytesOut, BytesIn, SegmentsOut, SegmentsIn;
            private TcpStats previous;

            internal Connection(int id, bool v6, bool loopback, ushort port)
            {
                Id = id;
                V6 = v6;
                Loopback = loopback;
                Port = port;
            }

            internal void Update(TcpStats current)
            {
                BytesOut += Since(previous.DataBytesOut, current.DataBytesOut);
                BytesIn += Since(previous.DataBytesIn, current.DataBytesIn);
                SegmentsOut += Since(previous.SegsOut, current.SegsOut);
                SegmentsIn += Since(previous.SegsIn, current.SegsIn);
                previous = current;
            }

            private static ulong Since(ulong previous, ulong current) => current >= previous ? current - previous : current;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Address6
        {
            internal uint A, B, C, D;

            internal byte[] ToBytes() => BitConverter.GetBytes(A).Concat(BitConverter.GetBytes(B))
                .Concat(BitConverter.GetBytes(C)).Concat(BitConverter.GetBytes(D)).ToArray();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TcpEndpoints
        {
            internal Address6 Local;
            internal uint LocalScope, LocalPort;
            internal Address6 Remote;
            internal uint RemoteScope, RemotePort;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TcpRow4
        {
            internal uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TcpRow6
        {
            internal uint State;
            internal TcpEndpoints Endpoints;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TcpStats
        {
            internal ulong DataBytesOut, DataSegsOut, DataBytesIn, DataSegsIn, SegsOut, SegsIn;
            internal uint SoftErrors, SoftErrorReason, SndUna, SndNxt, SndMax;
            internal ulong ThruBytesAcked;
            internal uint RcvNxt;
            internal ulong ThruBytesReceived;
        }

        private static readonly uint StatsSize = (uint)Marshal.SizeOf<TcpStats>();

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int type, uint reserved);

        [DllImport("iphlpapi.dll")]
        private static extern uint SetPerTcpConnectionEStats(ref TcpRow4 row, int type, ref byte rw, uint version, uint size, uint offset);

        [DllImport("iphlpapi.dll")]
        private static extern uint SetPerTcp6ConnectionEStats(ref TcpRow6 row, int type, ref byte rw, uint version, uint size, uint offset);

        [DllImport("iphlpapi.dll")]
        private static extern uint GetPerTcpConnectionEStats(ref TcpRow4 row, int type, IntPtr rw, uint rwVersion, uint rwSize,
            IntPtr ros, uint rosVersion, uint rosSize, out TcpStats rod, uint rodVersion, uint rodSize);

        [DllImport("iphlpapi.dll")]
        private static extern uint GetPerTcp6ConnectionEStats(ref TcpRow6 row, int type, IntPtr rw, uint rwVersion, uint rwSize,
            IntPtr ros, uint rosVersion, uint rosSize, out TcpStats rod, uint rodVersion, uint rodSize);
    }
}
