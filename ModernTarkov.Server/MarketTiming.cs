using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Models.Eft.Trade;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Services;

namespace ModernTarkov.Server;

// Optional aggregate measurements for synchronous operations. No request contents or player IDs.
internal static class MarketTiming
{
    private static ISptLogger<Mod> log = null!;
    private static readonly Dictionary<MethodBase, Samples> Stages = new();

    internal static void Install(Harmony harmony, ISptLogger<Mod> logger)
    {
        log = logger;
        Watch<RagfairController, GetOffersResult>("GetOffers", typeof(MongoId), typeof(SearchRequestData));
        Watch<RagfairCategoriesService, Dictionary<MongoId, int>>("GetCategoriesFromOffers",
            typeof(IEnumerable<RagfairOffer>), typeof(SearchRequestData), typeof(bool));
        Watch<RagfairSortHelper, List<RagfairOffer>>("SortOffers", typeof(List<RagfairOffer>), typeof(RagfairSort), typeof(int));
        Watch<RagfairController, GetItemPriceResult>("GetItemMinAvgMaxFleaPriceValues", typeof(GetMarketPriceRequestData), typeof(bool));
        Watch<RagfairController, ItemEventRouterResponse>("AddPlayerOffer", typeof(PmcData), typeof(AddOfferRequestData), typeof(MongoId));
        Watch<TradeController, ItemEventRouterResponse>("ConfirmRagfairTrading", typeof(PmcData), typeof(ProcessRagfairTradeRequestData), typeof(MongoId));

        void Watch<T, TResult>(string name, params Type[] args)
        {
            var method = AccessTools.DeclaredMethod(typeof(T), name, args);
            if (method?.ReturnType != typeof(TResult) || method.IsStatic)
                throw new MissingMethodException(typeof(T).Name, name);
            Stages[method] = new Samples();
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(MarketTiming), nameof(Start)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(MarketTiming), nameof(Finish)) { priority = Priority.Last });
        }
    }

    private static void Start(out (long Time, long Bytes) __state) =>
        __state = (Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());

    private static void Finish(MethodBase __originalMethod, (long Time, long Bytes) __state)
    {
        if (__state.Time == 0 || !Stages.TryGetValue(__originalMethod, out var stats)) return;
        var ms = Stopwatch.GetElapsedTime(__state.Time).TotalMilliseconds;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - __state.Bytes;
        string summary;
        lock (stats)
        {
            stats.Count++;
            stats.Total += ms;
            stats.Peak = Math.Max(stats.Peak, ms);
            stats.Bytes += bytes;
            if (stats.Count > 1 && stats.Count % 50 != 0) return;
            summary = $"Market {__originalMethod.Name} n={stats.Count} mean={stats.Total / stats.Count:F3}ms " +
                $"max={stats.Peak:F3}ms allocated={stats.Bytes / stats.Count}B/call";
        }
        log.Info(summary);
    }

    private sealed class Samples
    {
        internal long Count, Bytes;
        internal double Total, Peak;
    }
}
