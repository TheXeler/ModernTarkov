#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace ModernTarkov
{
    internal sealed class BundleIndex
    {
        internal const string Header = "X-ModernTarkov-Bundle-List-V1";
        private readonly string listPath;
        private readonly string metadataPath;
        private readonly Action<string> warn;
        private byte[]? savedChecksum;
        private readonly Dictionary<string, Entry> previous = new Dictionary<string, Entry>(StringComparer.Ordinal);

        internal readonly struct Entry
        {
            internal readonly string Path;
            internal readonly long Size, Utc;
            internal readonly uint Crc;

            internal Entry(string path, long size, long utc, uint crc)
            {
                Path = path;
                Size = size;
                Utc = utc;
                Crc = crc;
            }

            internal Entry WithCrc(uint crc) => new Entry(Path, Size, Utc, crc);
            internal bool Matches(Entry other) =>
                Size > 0 && Size == other.Size && Utc == other.Utc && Path == other.Path;
        }

        internal static Entry Stat(string path)
        {
            var file = new FileInfo(path);
            return new Entry(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, 0);
        }

        internal bool TryReuse(Entry stamp, out Entry cached) =>
            previous.TryGetValue(stamp.Path, out cached) && cached.Matches(stamp);

        internal BundleIndex(string directory, Action<string> warning)
        {
            warn = warning;
            listPath = Path.Combine(directory, "bundles.crc");
            metadataPath = Path.Combine(directory, "bundles.meta");
            if (!File.Exists(listPath) || !File.Exists(metadataPath)) return;

            try
            {
                var list = File.ReadAllBytes(listPath);
                var meta = File.ReadAllBytes(metadataPath);
                using var sha = SHA256.Create();
                using var records = new BinaryReader(new MemoryStream(meta));
                using var keys = new BinaryReader(new MemoryStream(list));
                if (meta.Length < 64 || !records.ReadBytes(32).SequenceEqual(sha.ComputeHash(meta, 32, meta.Length - 32))
                    || !records.ReadBytes(32).SequenceEqual(sha.ComputeHash(list)))
                    throw new InvalidDataException("Bundle index checksum mismatch.");

                while (keys.BaseStream.Position < list.Length)
                {
                    keys.ReadString();
                    var crc = keys.ReadUInt32();
                    var path = records.ReadString();
                    previous.Add(path, new Entry(path, records.ReadInt64(), records.ReadInt64(), crc));
                }
                if (records.BaseStream.Position != meta.Length) throw new InvalidDataException();
                savedChecksum = meta.Take(32).ToArray();
            }
            catch (Exception ex)
            {
                previous.Clear();
                warn($"Rebuilding bundle index: {ex.Message}");
            }
        }

        // Only relative names and content CRCs are shared. Both files use the same row order.
        internal string Save(IEnumerable<KeyValuePair<string, Entry>> entries)
        {
            using var list = new MemoryStream();
            using var meta = new MemoryStream();
            using var keys = new BinaryWriter(list);
            using var records = new BinaryWriter(meta);
            records.Write(new byte[64]);
            foreach (var pair in entries.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                keys.Write(pair.Key);
                keys.Write(pair.Value.Crc);
                records.Write(pair.Value.Path);
                records.Write(pair.Value.Size);
                records.Write(pair.Value.Utc);
            }

            var data = list.ToArray();
            var stamps = meta.ToArray();
            using var sha = SHA256.Create();
            sha.ComputeHash(data).CopyTo(stamps, 32);
            var checksum = sha.ComputeHash(stamps, 32, stamps.Length - 32);
            checksum.CopyTo(stamps, 0);
            try
            {
                if (savedChecksum == null || !checksum.SequenceEqual(savedChecksum))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(listPath)!);
                    Replace(listPath, data);
                    Replace(metadataPath, stamps);
                    savedChecksum = checksum;
                }
            }
            catch (Exception ex)
            {
                warn($"Could not persist bundle index: {ex.Message}");
            }

#if NET9_0_OR_GREATER
            return System.IO.Hashing.Crc32.HashToUInt32(data).ToString("X8");
#else
            return SPT.Custom.Utils.Crc32.HashToUInt32(data).ToString("X8");
#endif
        }

        private static void Replace(string path, byte[] data)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, data);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }
    }
}
