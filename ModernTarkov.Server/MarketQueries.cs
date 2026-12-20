using System.Reflection.Emit;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Services;

namespace ModernTarkov.Server;

internal static class MarketQueries
{
    internal static void InstallCounts(Harmony harmony)
    {
        var method = AccessTools.DeclaredMethod(typeof(RagfairCategoriesService), "GetCategoriesFromOffers",
            [typeof(IEnumerable<RagfairOffer>), typeof(SearchRequestData), typeof(bool)]);
        if (method?.ReturnType != typeof(Dictionary<MongoId, int>) || method.IsStatic ||
            Harmony.GetPatchInfo(method)?.Owners.Count > 0)
            throw new MissingMethodException("Unexpected or customized category aggregation.");
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(MarketQueries), nameof(ReplaceGrouping)));
    }

    // Keep SPT's original visibility predicate and key selector, but do not retain lists per group.
    private static IEnumerable<CodeInstruction> ReplaceGrouping(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var grouping = code.Single(i => i.operand is MethodInfo m && m.DeclaringType == typeof(Enumerable) &&
            m.Name == "GroupBy" && m.GetParameters().Length == 2 &&
            m.ReturnType == typeof(IEnumerable<IGrouping<MongoId, RagfairOffer>>));
        if (code[^1].opcode != OpCodes.Ret || code[^2].operand is not MethodInfo end ||
            end.DeclaringType != typeof(Enumerable) || end.Name != "ToDictionary" ||
            end.ReturnType != typeof(Dictionary<MongoId, int>) ||
            !code.Any(i => i.operand is MethodInfo selector &&
                selector.Name == "<GetCategoriesFromOffers>b__2_3" && selector.ReturnType == typeof(int) &&
                PatchProcessor.GetOriginalInstructions(selector).Any(op => op.operand is MethodInfo m &&
                    m.DeclaringType == typeof(Enumerable) && m.Name == "Count" && m.GetParameters().Length == 1)))
            throw new InvalidOperationException("Unexpected market grouping implementation.");
        grouping.operand = AccessTools.DeclaredMethod(typeof(MarketQueries), nameof(CountCategories));
        return code.Take(code.IndexOf(grouping) + 1).Append(code[^1]);
    }

    private static Dictionary<MongoId, int> CountCategories(IEnumerable<RagfairOffer> offers, Func<RagfairOffer, MongoId> key)
    {
        var counts = new Dictionary<MongoId, int>();
        foreach (var offer in offers)
            CollectionsMarshal.GetValueRefOrAddDefault(counts, key(offer), out _)++;
        return counts;
    }

    internal static void InstallPages(Harmony harmony)
    {
        var method = AccessTools.DeclaredMethod(typeof(RagfairController), "PaginateOffers",
            [typeof(SearchRequestData), typeof(GetOffersResult)]);
        if (method?.ReturnType != typeof(void) || method.IsStatic || Harmony.GetPatchInfo(method)?.Owners.Count > 0)
            throw new MissingMethodException("Unexpected or customized market pagination.");
        harmony.Patch(method, prefix: new HarmonyMethod(typeof(MarketQueries), nameof(Slice)));
    }

    private static bool Slice(SearchRequestData __0, GetOffersResult __1)
    {
        var limit = __0.Limit ?? 15;
        var page = __0.Page ?? 0;
        var offers = __1.Offers;
        // Preserve SPT's warning and fallback for invalid pages, including arithmetic overflow.
        if (offers == null || page < 0 || limit <= 0 || (long)page * limit >= offers.Count ||
            ((long)page + 1) * limit > int.MaxValue)
            return true;
        var start = page * limit;
        __1.Offers = offers.GetRange(start, Math.Min(limit, offers.Count - start));
        return false;
    }

    internal static void InstallSearch(Harmony harmony)
    {
        var method = AccessTools.DeclaredMethod(typeof(RagfairOfferHelper), "GetValidOffers",
            [typeof(SearchRequestData), typeof(HashSet<MongoId>), typeof(Dictionary<MongoId, TraderAssort>), typeof(PmcData)]);
        var display = AccessTools.DeclaredMethod(typeof(RagfairOfferHelper), "IsDisplayableOffer",
            [typeof(SearchRequestData), typeof(HashSet<MongoId>), typeof(Dictionary<MongoId, TraderAssort>),
                typeof(RagfairOffer), typeof(Item), typeof(PmcData), typeof(bool)]);
        if (method?.ReturnType != typeof(List<RagfairOffer>) || method.IsStatic ||
            display?.ReturnType != typeof(bool) || display.IsStatic || Harmony.GetPatchInfo(display)?.Owners.Count > 0)
            throw new MissingMethodException("Unexpected or customized ragfair visibility rules.");
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(MarketQueries), nameof(FilterBeforeClone)));
    }

    private static IEnumerable<CodeInstruction> FilterBeforeClone(IEnumerable<CodeInstruction> source)
    {
        var get = AccessTools.DeclaredMethod(typeof(RagfairOfferService), "GetOffers", Type.EmptyTypes);
        if (get?.ReturnType != typeof(List<RagfairOffer>) || get.IsStatic)
            throw new MissingMethodException("Unexpected ragfair offer collection.");
        var code = source.ToList();
        var reads = code.FindAll(i => i.Calls(get));
#if SPT41
        const int expectedReads = 1; // Both tiers share one enumeration.
#else
        const int expectedReads = 2;
#endif
        if (reads.Count != expectedReads)
            throw new InvalidOperationException("Unexpected market offer reads.");
        foreach (var read in reads)
        {
            code.InsertRange(code.IndexOf(read), [
                new CodeInstruction(OpCodes.Ldarg_2).MoveLabelsFrom(read), new(OpCodes.Ldarg_0)]);
            read.opcode = OpCodes.Call;
            read.operand = AccessTools.DeclaredMethod(typeof(MarketReadModel), nameof(MarketReadModel.Candidates));
        }
        return code;
    }

    // IsDisplayableOffer requires the first item's template to belong to itemsToAdd.
    // Apply only this necessary condition early. Keep SPT order, ownership and all later checks.
    internal static List<RagfairOffer> Candidates(List<RagfairOffer> offers, HashSet<MongoId> templates,
        RagfairOfferHelper helper)
    {
        if (helper.GetType() != typeof(RagfairOfferHelper) || offers.Count <= templates.Count)
            return offers;
        List<RagfairOffer>? matches = null;
        for (var i = 0; i < offers.Count; i++)
        {
            var offer = offers[i];
            if (offer?.Items is not { Count: > 0 } items || items[0] is not { } root)
                return offers;
            if (templates.Contains(root.Template))
            {
                matches?.Add(offer);
                continue;
            }
            matches ??= offers.GetRange(0, i);
        }
        return matches ?? offers;
    }

    internal static void InstallQuestChecks(Harmony harmony)
    {
        var method = AccessTools.DeclaredMethod(typeof(RagfairOfferHelper), "TraderOfferItemQuestLocked",
            [typeof(RagfairOffer), typeof(Dictionary<MongoId, TraderAssort>)]);
        if (method?.ReturnType != typeof(bool) || method.IsStatic || Harmony.GetPatchInfo(method)?.Owners.Count > 0)
            throw new MissingMethodException("Unexpected or customized trader quest check.");
        harmony.Patch(method, prefix: new HarmonyMethod(typeof(MarketQueries), nameof(QuestLocked)));
    }

    // The original scans the same barter dictionary once per item. Probe its existing keys instead.
    internal static bool QuestLocked(RagfairOffer __0, Dictionary<MongoId, TraderAssort> __1, ref bool __result)
    {
        if (__0?.Items is not { Count: > 0 } items || __0.User == null ||
            !__1.TryGetValue(__0.User.Id, out var trader) || trader?.BarterScheme is not { } barter)
            return true;

        foreach (var item in items)
        {
            if (item == null)
                return true;
            if (!barter.TryGetValue(item.Id, out var alternatives))
                continue;
            foreach (var alternative in alternatives)
                foreach (var requirement in alternative)
                    if (requirement.SptQuestLocked == true)
                    {
                        __result = true;
                        return false;
                    }
        }
        __result = false;
        return false;
    }
}
