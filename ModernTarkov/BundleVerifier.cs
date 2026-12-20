using System;
using System.Buffers;
using System.IO;
using SPT.Custom.Utils;

namespace ModernTarkov
{
    internal static class BundleVerifier
    {
        internal static BundleIndex.Entry? Measure(BundleIndex.Entry stamp)
        {
            using var stream = File.OpenRead(stamp.Path);
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                uint crc = uint.MaxValue;
                int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
                    crc = Crc32.Update(crc, buffer.AsSpan(0, count));
                if (stamp.Matches(BundleIndex.Stat(stamp.Path))) return stamp.WithCrc(~crc);
                return null;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }
}
