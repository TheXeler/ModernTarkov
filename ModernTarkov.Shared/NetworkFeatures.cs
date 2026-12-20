#nullable enable
using System;
using System.Collections.Generic;
using System.Text;

namespace ModernTarkov
{
    [Flags]
    internal enum Feature
    {
        None = 0,
        Receipts = 1 << 0,
        Skills = 1 << 1,
        QuestProgress = 1 << 2,
        Prices = 1 << 3,
        Assortments = 1 << 4,
        Quests = 1 << 5,
        Dialogue = 1 << 6,
        ListingFees = 1 << 7,
        Estimates = 1 << 8,
        BundleDigest = 1 << 9,
        FikaPresence = 1 << 10,
        MarketCategories = 1 << 11,
        PackedCategories = 1 << 12,
        EmergencyExtract = 1 << 13,
        FikaDeployment = 1 << 14,
        FikaContinuity = 1 << 15,
        GlobalsIntegral = 1 << 16
    }

    internal static class NetworkFeatures
    {
        internal const string RequestHeader = "X-ModernTarkov-Features";
        internal const string ResponseHeader = "X-ModernTarkov-Enabled-Features";
        private static readonly (Feature Flag, string Name, int Revision)[] Definitions =
        {
            (Feature.Receipts, "receipts", 2),
            (Feature.Skills, "skills", 1),
            (Feature.QuestProgress, "quest-progress", 1),
            (Feature.Prices, "prices", 1),
            (Feature.Assortments, "assorts", 1),
            (Feature.Quests, "quests", 1),
            (Feature.Dialogue, "dialogue", 1),
            (Feature.ListingFees, "listing-fees", 1),
            (Feature.Estimates, "estimates", 1),
            (Feature.BundleDigest, "bundle-digest", 1),
            (Feature.FikaPresence, "fika-presence", 1),
            (Feature.MarketCategories, "market-categories", 1),
            (Feature.PackedCategories, "packed-categories", 1),
            (Feature.EmergencyExtract, "emergency-extract", 1),
            (Feature.FikaDeployment, "fika-deployment", 1),
            (Feature.FikaContinuity, "fika-continuity", 1),
            (Feature.GlobalsIntegral, "globals-integral", 1)
        };

        internal static Feature Normalize(Feature flags)
        {
            if ((flags & Feature.Receipts) == 0) flags &= ~(Feature.Skills | Feature.QuestProgress);
            if ((flags & Feature.MarketCategories) == 0) flags &= ~Feature.PackedCategories;
            if ((flags & Feature.FikaDeployment) == 0) flags &= ~Feature.FikaContinuity;
            return flags;
        }

        internal static int Count(Feature flags)
        {
            flags = Normalize(flags);
            var count = 0;
            foreach (var entry in Definitions)
                if ((flags & entry.Flag) != 0)
                    count++;
            return count;
        }

        internal static string Encode(Feature flags)
        {
            var text = new StringBuilder("1");
            flags = Normalize(flags);
            foreach (var entry in Definitions)
                if ((flags & entry.Flag) != 0)
                    text.Append(';').Append(entry.Name).Append('=').Append(entry.Revision);
            return text.ToString();
        }

        // No comma folding: a duplicated header or name makes the selection ambiguous.
        internal static bool TrySelect(string? table, Feature local, out Feature enabled)
        {
            enabled = Feature.None;
            if (string.IsNullOrEmpty(table) || table.Length > 1024)
                return false;
            var entries = table.Split(';');
            if (entries[0] != "1")
                return false;
            var names = new HashSet<string>(StringComparer.Ordinal);
            var selected = Feature.None;
            for (int i = 1; i < entries.Length; i++)
            {
                var entry = entries[i];
                var split = entry.IndexOf('=');
                if (split <= 0 || split >= entry.Length - 1 || entry[split + 1] == '0')
                    return false;
                var name = entry.Substring(0, split);
                foreach (var c in name)
                    if (!(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '-')
                        return false;
                if (!names.Add(name) || !int.TryParse(entry.Substring(split + 1),
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                    out var revision) || revision <= 0)
                    return false;
                foreach (var known in Definitions)
                    if (known.Name == name && known.Revision == revision)
                        selected |= known.Flag;
            }
            enabled = Normalize(local & selected);
            return true;
        }
    }
}
