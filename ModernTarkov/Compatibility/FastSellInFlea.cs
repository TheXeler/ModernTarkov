using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using EFT.InventoryLogic;
using HarmonyLib;

namespace ModernTarkov.Compatibility
{
    internal static class FastSellInFlea
    {
        internal const string Id = "katrin0522.FastSellInFlea";
        private static readonly Version MinimumVersion = new Version(1, 2, 0);
        private static readonly Version MaximumVersion = MinimumVersion;

        private static bool Supported(Version value, Version minimum, Version maximum) =>
            value >= minimum && (maximum == null || value <= maximum);

        internal static void Install(ManualLogSource logger)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Id, out var plugin))
                return;
            var version = plugin.Metadata.Version;
            if (!Supported(version, MinimumVersion, MaximumVersion))
            {
                logger.LogInfo($"Skipping combined listing fees for unsupported FastSellInFlea {version}.");
                return;
            }

            var harmony = new Harmony(Plugin.PluginId + ".fast-sell-fees");
            try
            {
                var type = plugin.Instance.GetType().Assembly.GetType("FastSellInFlea.Utils.FleaUtils", true);
                const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly;
                foreach (var signature in new[]
                {
                    new[] { typeof(Item), typeof(double), typeof(Action<bool>) },
                    new[] { typeof(IEnumerable<Item>), typeof(double) }
                })
                {
                    var method = type.GetMethod("TryAddOfferToFlea", flags, null, signature, null);
                    FleaFees.Watch(harmony, method);
                }
                logger.LogInfo($"FastSellInFlea {version} single and batch listing hooks ready.");
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                logger.LogWarning($"Skipping FastSellInFlea {version} listing hooks: {error.Message}");
            }
        }
    }
}
