using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT.UI.Ragfair;
using HarmonyLib;

namespace ModernTarkov
{
    // Only cache the min/avg/max estimate. Tradable offers and purchase checks stay live.
    internal static class MarketPrices
    {
        private static readonly ConditionalWeakTable<Class308, Dictionary<string, Entry>> Sessions =
            new ConditionalWeakTable<Class308, Dictionary<string, Entry>>();
        private static int seconds;
        private static long generation;
        internal static void Invalidate() => Interlocked.Increment(ref generation);

        internal static void Install(ConfigFile config, ManualLogSource logger)
        {
            seconds = config.Bind("Network", "MarketEstimateCacheSeconds", 5,
                new ConfigDescription("Reuse successful item price estimates for this many seconds. Zero disables reuse.",
                    new AcceptableValueRange<int>(0, 10))).Value;
            if (seconds == 0)
                return;
            var harmony = new Harmony(Plugin.PluginId + ".market-estimates");
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(Class308), "GetMarketPrices",
                    new[] { typeof(string), typeof(Callback<ItemMarketPrices>) });
                if (target?.ReturnType != typeof(void) || target.IsStatic)
                    throw new MissingMethodException("Unexpected GetMarketPrices signature.");
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(MarketPrices), nameof(Prefix)));
                ClientVersionPatch.Register(Feature.Estimates);
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                logger.LogWarning($"Skipping market estimate cache: {error.Message}");
            }
        }

        private static bool Prefix(Class308 __instance, string __0, ref Callback<ItemMarketPrices> __1)
        {
            if (__1 == null || string.IsNullOrEmpty(__0) ||
                !Uri.TryCreate(__instance.Gclass1392_0?.RagFair, UriKind.Absolute, out var server) ||
                !ClientVersionPatch.IsEnabled(Feature.Estimates, server))
                return true;

            var cache = Sessions.GetOrCreateValue(__instance);
            var revision = Interlocked.Read(ref generation);
            var key = __0;
            var callback = __1;
            Entry found;
            lock (cache)
                cache.TryGetValue(key, out found);
            if (found != null && found.Revision == revision && DateTime.UtcNow < found.Expires)
            {
                Plugin.ReportMarket("estimate_local");
                callback(new Result<ItemMarketPrices>(found.Copy()));
                return false;
            }

            var started = DateTime.UtcNow;
            Plugin.ReportMarket("estimate_fetch");
            __1 = result =>
            {
                if (result.Succeed && result.Value != null && revision == Interlocked.Read(ref generation))
                {
                    lock (cache)
                    {
                        if (cache.Count >= 256)
                            cache.Clear();
                        if (!cache.TryGetValue(key, out var prior) || prior.Started <= started)
                            cache[key] = new Entry(result.Value, revision, started);
                    }
                }
                callback(result);
            };
            return true;
        }

        private sealed class Entry
        {
            internal readonly long Revision;
            internal readonly DateTime Started;
            internal readonly DateTime Expires;
            private readonly float min, avg, max;

            internal Entry(ItemMarketPrices value, long revision, DateTime started)
            {
                Revision = revision;
                Started = started;
                Expires = started.AddSeconds(seconds);
                (min, avg, max) = (value.min, value.avg, value.max);
            }

            internal ItemMarketPrices Copy() => new ItemMarketPrices { min = min, avg = avg, max = max };
        }
    }
}
