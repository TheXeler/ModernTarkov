using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ModernTarkov
{
    // UnityFS with a combined block table and directory. Never reinterpret unknown layouts.
    internal sealed class UnityBundle
    {
        private readonly byte[] header, table;
        private readonly int sizes, blocks, entries;
        private readonly long dataStart, dataEnd;
        internal readonly string Cab;

        private static int Big(byte[] bytes, int at) =>
            BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
        private static long Long(byte[] bytes, int at) =>
            BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(at));
        private static void Put(byte[] bytes, int at, int value) =>
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at), value);

        private static void Require(bool ok)
        {
            if (!ok) throw new InvalidDataException("Unexpected UnityFS structure or external reference");
        }

        private static byte[] Read(Stream file, int length)
        {
            var data = new byte[length];
            for (int pos = 0; pos < length;)
            {
                int n = file.Read(data, pos, length - pos);
                if (n == 0) throw new EndOfStreamException();
                pos += n;
            }
            return data;
        }

        private static int Length(byte[] source, ref int pos, int length)
        {
            if (length == 15)
            {
                int extra;
                do { extra = source[pos++]; length = checked(length + extra); } while (extra == 255);
            }
            return length;
        }

        // Unity uses raw LZ4 blocks for compression types 2 and 3.
        private static byte[] Decode(byte[] source, int size, int compression)
        {
            if (compression == 0) { Require(source.Length == size); return source; }
            if (compression != 2 && compression != 3) throw new NotSupportedException("Unsupported compression");
            var result = new byte[size];
            int write = 0, read = 0;
            while (read < source.Length)
            {
                int token = source[read++];
                int count = Length(source, ref read, token >> 4);
                Buffer.BlockCopy(source, read, result, write, count);
                read += count;
                write += count;
                if (read == source.Length) break;
                int distance = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(read));
                read += 2;
                count = checked(4 + Length(source, ref read, token & 15));
                Require(distance > 0 && distance <= write && count <= size - write);
                for (int j = 0; j < count; j++, write++) result[write] = result[write - distance];
            }
            Require(write == size);
            return result;
        }

        internal UnityBundle(Stream file)
        {
            file.Position = 0;
            var prefix = Read(file, 96);
            int version = Big(prefix, 8);
            if (Encoding.ASCII.GetString(prefix, 0, 8) != "UnityFS\0" || version < 6 || version > 8)
                throw new NotSupportedException("Unsupported bundle format");
            int end = Array.IndexOf(prefix, (byte)0, 12);
            Require(end >= 12);
            sizes = Array.IndexOf(prefix, (byte)0, end + 1) + 1;
            Require(sizes > end && Long(prefix, sizes) == file.Length);
            int length = sizes + 20;
            if (version >= 7) length = (length + 15) & ~15;
            header = prefix.AsSpan(0, length).ToArray();
            int packed = Big(header, sizes + 8), raw = Big(header, sizes + 12);
            int flags = Big(header, sizes + 16);
            Require((flags & ~0x2bf) == 0x40 && packed > 0 && packed <= 4194304 && raw > 0 && raw <= 4194304);
            bool tail = (flags & 128) != 0;
            file.Position = tail ? file.Length - packed : length;
            table = Decode(Read(file, packed), raw, flags & 63);
            dataStart = tail ? length : length + packed;
            if ((flags & 512) != 0) dataStart = (dataStart + 15) & ~15L;
            dataEnd = tail ? file.Length - packed : file.Length;
            blocks = Big(table, 16);
            Require(blocks > 0 && blocks <= (table.Length - 24) / 10);
            entries = 24 + blocks * 10;
            int count = Big(table, entries - 4);
            if (count < 1 || count > 2) return;
            int name = entries + 20;
            string cab = Encoding.ASCII.GetString(table, name, 36);
            if (table[name + 36] == 0 && Regex.IsMatch(cab, "^CAB-[0-9a-fA-F]{32}$")) Cab = cab;
        }

        internal void Rewrite(Stream file, Stream output, string replacement)
        {
            Require(Cab != null && Regex.IsMatch(replacement, "^CAB-[0-9a-f]{32}$"));
            int second = entries + 57;
            long serialized = Long(table, entries + 8);
            Require(Big(table, entries - 4) == 2 && Long(table, entries) == 0 &&
                serialized > 0 && serialized <= 32 * 1024 * 1024 && Long(table, second) == serialized &&
                Encoding.ASCII.GetString(table, second + 20, table.Length - second - 20) == Cab + ".resS\0");

            // Decode only blocks touching the serialized file. Keep streamed texture data compressed.
            file.Position = dataStart;
            long total = 0, packed = 0;
            using var prefix = new MemoryStream();
            for (int i = 20; i < entries - 4; i += 10)
            {
                int raw = Big(table, i), length = Big(table, i + 4);
                Require(raw > 0 && length > 0);
                if (total < serialized)
                {
                    Require(raw <= 8388608 && length <= 8388608 && table[i + 8] == 0 && table[i + 9] <= 3);
                    var block = Decode(Read(file, length), raw, table[i + 9]);
                    prefix.Write(block, 0, raw);
                    Put(table, i + 4, raw);
                    table[i + 9] = 0;
                }
                total += raw;
                packed += length;
            }
            Require(dataStart + packed == dataEnd && total - serialized == Long(table, second + 8));
            FixPaths(prefix.GetBuffer().AsSpan(0, (int)serialized), replacement);
            var id = Encoding.ASCII.GetBytes(replacement);
            id.CopyTo(table, entries + 20);
            id.CopyTo(table, second + 20);
            Array.Clear(table, 0, 16); // optional uncompressed data hash
            long size = header.Length + prefix.Length + dataEnd - file.Position + table.Length;
            BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(sizes), size);
            Put(header, sizes + 8, table.Length);
            Put(header, sizes + 16, 0xc0); // combined uncompressed directory at EOF
            output.Write(header, 0, header.Length);
            prefix.WriteTo(output);
            var buffer = new byte[65536];
            while (file.Position < dataEnd)
            {
                int n = file.Read(buffer, 0, (int)Math.Min(buffer.Length, dataEnd - file.Position));
                if (n == 0) throw new EndOfStreamException();
                output.Write(buffer, 0, n);
            }
            output.Write(table, 0, table.Length);
            Require(output.Length == size);
        }

        private void FixPaths(Span<byte> data, string replacement)
        {
            var marker = Encoding.ASCII.GetBytes("CAB-");
            var path = Encoding.ASCII.GetBytes($"archive:/{Cab}/{Cab}.resS");
            var updated = Encoding.ASCII.GetBytes($"archive:/{replacement}/{replacement}.resS");
            int count = 0, cursor = 0;
            while (cursor < data.Length)
            {
                int found = data.Slice(cursor).IndexOf(marker);
                if (found < 0) break;
                int start = cursor + found - 9;
                // Only change exact length-prefixed self references. Reject foreign or ambiguous CAB names.
                Require(start >= 4 && BinaryPrimitives.ReadInt32LittleEndian(data.Slice(start - 4)) == path.Length &&
                    data.Slice(start, path.Length).SequenceEqual(path));
                updated.AsSpan().CopyTo(data.Slice(start));
                cursor = start + path.Length;
                count++;
            }
            Require(count > 0);
        }
    }
}
