using HarmonyLib;
using Microsoft.AspNetCore.Http;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Servers.Http;

namespace ModernTarkov.Server;

internal static class MarketCategories
{
    private sealed record Snapshot(string Token, Dictionary<MongoId, int> Counts);
    private static readonly Dictionary<MongoId, Snapshot> Snapshots = new();
    private static readonly AsyncLocal<(string? Token, bool Pack)> Requested = new();

    internal static void Install(Harmony harmony)
    {
        var handle = ProtocolNegotiation.HttpHandler;
        var search = AccessTools.DeclaredMethod(typeof(RagfairController), "GetOffers", [typeof(MongoId), typeof(SearchRequestData)]);
        if (handle?.ReturnType != typeof(Task) || handle.IsStatic ||
            search?.ReturnType != typeof(GetOffersResult) || search.IsStatic)
            throw new MissingMethodException("Unexpected market search signature.");
        harmony.Patch(handle, prefix: new HarmonyMethod(typeof(MarketCategories), nameof(Begin)),
            finalizer: new HarmonyMethod(typeof(MarketCategories), nameof(End)));
        harmony.Patch(search, postfix: new HarmonyMethod(typeof(MarketCategories), nameof(Encode)) { priority = Priority.Last });
    }

    private static void Begin(HttpContext __1, out (string?, bool) __state)
    {
        __state = Requested.Value;
        Requested.Value = default;
        var request = __1.Request;
        if (request.Path.Value == VersionProtocol.SearchPath &&
            request.Headers.TryGetValue(VersionProtocol.CategoriesHeader, out var header) && header.Count == 1 &&
            (header[0] == "1" || Guid.TryParseExact(header[0], "N", out _)) &&
            ProtocolNegotiation.AcceptsOptimizedResponses(request, Feature.MarketCategories))
            Requested.Value = (header[0], ProtocolNegotiation.Supports(Feature.PackedCategories) &&
                request.Headers.TryGetValue(VersionProtocol.PackedHeader, out var pack) && pack.Count == 1 && pack[0] == "1");
    }

    private static void End((string?, bool) __state) => Requested.Value = __state;

    private static void Encode(MongoId __0, ref GetOffersResult __result)
    {
        if (Requested.Value.Token is { } token && __result?.Categories is { Count: >= 128 and <= 32768 })
        {
            __result = Prepare(__0, __result, token);
            if (Requested.Value.Pack && __result.Categories!.Count >= 128)
                __result = Pack(__result);
        }
    }

    // Separate columns keep common ID prefixes aligned after Base64 and compress repeated counts well.
    internal static GetOffersResult Pack(GetOffersResult response)
    {
        var entries = response.Categories!;
        var bytes = new byte[entries.Count * 16];
        int i = 0;
        foreach (var (id, count) in entries)
        {
            var text = id.ToString();
            if (count < 0 || text.Length != 24 ||
                Convert.FromHexString(text, bytes.AsSpan(i * 12, 12), out _, out _) != System.Buffers.OperationStatus.Done)
                return response;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(entries.Count * 12 + i * 4), count);
            i++;
        }
        var packed = response with { Categories = [], ExtensionData = new(response.ExtensionData!) };
        packed.ExtensionData[VersionProtocol.PackedField] = Convert.ToBase64String(bytes);
        return packed;
    }

    internal static GetOffersResult Prepare(MongoId session, GetOffersResult response, string token)
    {
        // Never change the controller's source dictionary or retain offers in this cache.
        var current = new Snapshot(Guid.NewGuid().ToString("N"), new(response.Categories!));
        Snapshot? prior;
        lock (Snapshots)
        {
            Snapshots.TryGetValue(session, out prior);
            if (prior == null && Snapshots.Count >= 32)
                Snapshots.Remove(Snapshots.Keys.First());
            Snapshots[session] = current;
        }

        var full = response with
        {
            ExtensionData = response.ExtensionData == null ? [] : new(response.ExtensionData)
        };
        var extra = full.ExtensionData;
        extra[VersionProtocol.CategoriesVersion] = current.Token;
        extra[VersionProtocol.CategoriesCount] = current.Counts.Count;
        if (prior == null || token != prior.Token)
            return full;

        var changed = new Dictionary<MongoId, int>();
        var removed = new List<MongoId>();
        var limit = current.Counts.Count / 2;
        foreach (var pair in current.Counts)
        {
            if (!prior.Counts.TryGetValue(pair.Key, out var old) || old != pair.Value)
                changed.Add(pair.Key, pair.Value);
            if (changed.Count > limit) return full;
        }
        foreach (var key in prior.Counts.Keys)
        {
            if (!current.Counts.ContainsKey(key)) removed.Add(key);
            if (changed.Count + removed.Count > limit) return full;
        }

        extra[VersionProtocol.CategoriesBase] = prior.Token;
        extra[VersionProtocol.CategoriesRemoved] = removed;
        // SPT's record copy constructor resets ExtensionData on every clone.
        return response with { Categories = changed, ExtensionData = extra };
    }
}
