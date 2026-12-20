using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ModernTarkov
{
    internal static class PriceProtocol
    {
        internal const string PathPrefix = "/client/items/prices/";
        internal const string VersionHeader = "X-ModernTarkov-Price-Version";

        internal static string Version(IEnumerable<KeyValuePair<string, double>> prices,
            IEnumerable<KeyValuePair<string, double>> currencies)
        {
            using var data = new MemoryStream();
            using (var writer = new BinaryWriter(data, Encoding.UTF8, true))
            {
                writer.Write(1);
                WriteTable(writer, prices);
                WriteTable(writer, currencies);
            }

            data.Position = 0;
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", string.Empty);
        }

        private static void WriteTable(BinaryWriter writer, IEnumerable<KeyValuePair<string, double>> entries)
        {
            var sorted = entries.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToArray();
            writer.Write(sorted.Length);
            foreach (var entry in sorted)
            {
                writer.Write(entry.Key);
                writer.Write(entry.Value);
            }
        }
    }
}
