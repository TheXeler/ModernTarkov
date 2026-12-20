using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Services;
using SPTarkov.Server.Core.Utils;

namespace ModernTarkov.Server;

// Cache membership and original positions only. Price, stock and eligibility remain live.
internal static class MarketReadModel
{
    private static readonly ConditionalWeakTable<RagfairOfferHolder, State> States = new();
    private static readonly ConditionalWeakTable<List<RagfairOffer>, Snapshot> FullReads = new();
    private static FieldInfo holderField = null!;
    private static volatile bool ready;

    private sealed class State
    {
        internal int Writers;
        internal long Epoch;
        internal Snapshot? Current;
    }

    private sealed class Snapshot(List<RagfairOffer> source)
    {
        internal readonly List<RagfairOffer> All = source;
        internal readonly long Created = Environment.TickCount64;
        internal readonly Dictionary<MongoId, List<int>> Positions = new();
        internal readonly Dictionary<(bool Unlocked, OfferOwnerType Owner), Dictionary<MongoId, int>> Counts = new();

        internal List<RagfairOffer> Select(HashSet<MongoId> templates, RagfairOfferHelper helper)
        {
            if (templates.Count > 64)
                return MarketQueries.Candidates(new List<RagfairOffer>(All), templates, helper);
            var hits = new List<int>();
            foreach (var key in templates)
                if (Positions.TryGetValue(key, out var indices))
                {
                    if (hits.Count + indices.Count > All.Count / 4)
                        return MarketQueries.Candidates(new List<RagfairOffer>(All), templates, helper);
                    hits.AddRange(indices);
                }
            if (templates.Count > 1) hits.Sort();
            var result = new List<RagfairOffer>(hits.Count);
            foreach (var index in hits) result.Add(All[index]);
            return result;
        }
    }

    internal static void Install(Harmony harmony)
    {
        holderField = AccessTools.DeclaredField(typeof(RagfairOfferService), "<ragfairOfferHolder>P");
        if (holderField?.FieldType != typeof(RagfairOfferHolder) || holderField.IsStatic)
            throw new MissingFieldException("Unexpected market holder.");
        foreach (var type in new[] { typeof(RagfairOfferService), typeof(RagfairOfferHolder) })
        {
            var read = AccessTools.DeclaredMethod(type, "GetOffers", Type.EmptyTypes);
            if (read?.ReturnType != typeof(List<RagfairOffer>) || read.IsStatic ||
                Harmony.GetPatchInfo(read)?.Owners.Count > 0)
                throw new InvalidOperationException("Customized market source.");
        }
        foreach (var method in new[] {
            AccessTools.DeclaredMethod(typeof(RagfairOfferHolder), "AddOffer", [typeof(RagfairOffer)]),
            AccessTools.DeclaredMethod(typeof(RagfairOfferHolder), "RemoveOffer", [typeof(MongoId), typeof(bool)]) })
        {
            if (method?.ReturnType != typeof(void) || method.IsStatic) throw new MissingMethodException("Market mutation");
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(MarketReadModel), nameof(Begin)),
                finalizer: new HarmonyMethod(typeof(MarketReadModel), nameof(End)));
        }
        var categories = AccessTools.DeclaredMethod(typeof(RagfairController), "GetSpecificCategories",
            [typeof(PmcData), typeof(SearchRequestData), typeof(List<RagfairOffer>)]);
        if (categories?.ReturnType != typeof(Dictionary<MongoId,int>) || categories.IsStatic)
            throw new MissingMethodException("GetSpecificCategories");
        harmony.Patch(categories, transpiler: new HarmonyMethod(typeof(MarketReadModel), nameof(ReplaceGlobalRead)));
        var aggregate = AccessTools.DeclaredMethod(typeof(RagfairCategoriesService), "GetCategoriesFromOffers",
            [typeof(IEnumerable<RagfairOffer>), typeof(SearchRequestData), typeof(bool)]);
        if (aggregate?.ReturnType != typeof(Dictionary<MongoId, int>) || aggregate.IsStatic)
            throw new MissingMethodException("GetCategoriesFromOffers");
        harmony.Patch(aggregate, prefix: new HarmonyMethod(typeof(MarketReadModel), nameof(Reuse)),
            postfix: new HarmonyMethod(typeof(MarketReadModel), nameof(Remember)));
        ready = true;
    }

    private static void Begin(RagfairOfferHolder __instance, out State __state)
    {
        var state = __state = States.GetValue(__instance, _ => new State());
        lock (state)
        {
            state.Writers++;
            state.Epoch++;
            state.Current = null;
        }
    }

    private static void End(State? __state)
    {
        if (__state != null) lock (__state) __state.Writers--;
    }

    private static Snapshot? Read(RagfairOfferService service)
    {
        if (!ready || service.GetType() != typeof(RagfairOfferService) ||
            holderField.GetValue(service) is not RagfairOfferHolder holder || holder.GetType() != typeof(RagfairOfferHolder))
            return null;
        var state = States.GetValue(holder, _ => new State());
        long epoch;
        lock (state)
        {
            if (state.Writers != 0) return null;
            if (state.Current is { } existing && Environment.TickCount64 - existing.Created < 2000)
                return existing;
            epoch = state.Epoch;
        }
        var snapshot = new Snapshot(service.GetOffers());
        for (int i = 0; i < snapshot.All.Count; i++)
        {
            if (snapshot.All[i]?.Items is not { Count: > 0 } items || items[0] is not { } root) return null;
            if (!snapshot.Positions.TryGetValue(root.Template, out var group))
                snapshot.Positions.Add(root.Template, group = new List<int>());
            group.Add(i);
        }
        lock (state)
        {
            if (state.Writers != 0 || state.Epoch != epoch) return null;
            state.Current = snapshot;
        }
        return snapshot;
    }

    internal static List<RagfairOffer>? Ordered(RagfairOfferService service, MongoId template)
    {
        if (Read(service) is not { } snapshot || !snapshot.Positions.TryGetValue(template, out var positions))
            return null;
        var result = new List<RagfairOffer>(positions.Count);
        foreach (var pos in positions) result.Add(snapshot.All[pos]);
        return result;
    }

    internal static List<RagfairOffer> Candidates(RagfairOfferService service, HashSet<MongoId> templates,
        RagfairOfferHelper helper)
    {
        if (helper.GetType() == typeof(RagfairOfferHelper) && templates.Count <= 64 && Read(service) is { } snapshot)
            return snapshot.Select(templates, helper);
        return MarketQueries.Candidates(service.GetOffers(), templates, helper);
    }

    private static IEnumerable<CodeInstruction> ReplaceGlobalRead(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        var read = AccessTools.DeclaredMethod(typeof(RagfairOfferService), "GetOffers", Type.EmptyTypes);
        var call = code.Single(i => i.Calls(read));
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.DeclaredMethod(typeof(MarketReadModel), nameof(Global));
        return code;
    }

    private static List<RagfairOffer> Global(RagfairOfferService service)
    {
        if (Read(service) is not { } snapshot) return service.GetOffers();
        var result = new List<RagfairOffer>(snapshot.All);
        FullReads.Add(result, snapshot);
        return result;
    }

    // Never share filtered, linked, required, or payment-dependent subsets.
    private static bool Reuse(IEnumerable<RagfairOffer> __0, SearchRequestData __1, bool __2,
        ref Dictionary<MongoId,int> __result, out Snapshot? __state)
    {
        __state = null;
        if (__0 is not List<RagfairOffer> all || __1.RemoveBartering == true || __1.NeededSearchId.HasValue ||
            !FullReads.TryGetValue(all, out var snapshot)) return true;
        lock (snapshot.Counts)
        {
            if (!snapshot.Counts.TryGetValue((__2, __1.OfferOwnerType.GetValueOrDefault()), out var counts))
            {
                __state = snapshot;
                return true;
            }
            __result = new(counts);
            return false;
        }
    }

    private static void Remember(SearchRequestData __1, bool __2, Dictionary<MongoId,int> __result, Snapshot? __state)
    {
        if (__state == null || __result == null) return;
        lock (__state.Counts)
            if (__state.Counts.Count < 6)
                __state.Counts.TryAdd((__2, __1.OfferOwnerType.GetValueOrDefault()), new(__result));
    }
}
