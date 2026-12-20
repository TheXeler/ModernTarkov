using HarmonyLib;
using Microsoft.AspNetCore.Http;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Game;
using SPTarkov.Server.Core.Servers.Http;

namespace ModernTarkov.Server;

internal static class TraderPrices
{
    private static readonly AsyncLocal<string?> RequestedVersion = new();
    private static readonly object PriceGate = new();
    private static KeyValuePair<MongoId, double>[] previousPrices = [];
    private static KeyValuePair<string, double>[] previousCurrencies = [];
    private static string? version;

    internal static void Install(Harmony harmony)
    {
        var handle = ProtocolNegotiation.HttpHandler;
        var getPrices = AccessTools.DeclaredMethod(typeof(TraderController), nameof(TraderController.GetItemPrices));
        harmony.Patch(handle, new HarmonyMethod(typeof(TraderPrices), nameof(BeginRequest)),
            finalizer: new HarmonyMethod(typeof(TraderPrices), nameof(EndRequest)));
        harmony.Patch(getPrices, postfix: new HarmonyMethod(typeof(TraderPrices), nameof(UseSharedTable)));
    }

    private static void BeginRequest(HttpContext __1, out string? __state)
    {
        __state = RequestedVersion.Value;
        var request = __1.Request;
        RequestedVersion.Value = request.Path.Value?.StartsWith(PriceProtocol.PathPrefix, StringComparison.Ordinal) == true &&
                                 request.Headers.TryGetValue(PriceProtocol.VersionHeader, out var header) &&
                                 header.Count == 1 && header[0]?.Length == 64 && ProtocolNegotiation.AcceptsOptimizedResponses(request, Feature.Prices)
            ? header[0] : null;
    }

    private static void EndRequest(string? __state) => RequestedVersion.Value = __state;

    private static void UseSharedTable(ref GetItemPricesResponse __result)
    {
        if (RequestedVersion.Value is { } requested && __result.Prices is { Count: > 0 } prices &&
            __result.CurrencyCourses is { Count: > 0 } currencies && requested == GetVersion(prices, currencies))
            __result = __result with { Prices = null, CurrencyCourses = null };
    }

    private static string GetVersion(Dictionary<MongoId, double> prices, Dictionary<string, double> currencies)
    {
        lock (PriceGate)
        {
            // Mods can update the SPT dictionaries in place. Rehash only when their contents change.
            if (version == null || !prices.SequenceEqual(previousPrices) || !currencies.SequenceEqual(previousCurrencies))
            {
                previousPrices = prices.ToArray();
                previousCurrencies = currencies.ToArray();
                version = PriceProtocol.Version(previousPrices.Select(entry =>
                    new KeyValuePair<string, double>(entry.Key.ToString(), entry.Value)), previousCurrencies);
            }

            return version;
        }
    }
}
