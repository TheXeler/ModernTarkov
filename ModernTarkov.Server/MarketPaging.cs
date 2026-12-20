using System.Reflection.Emit;
using HarmonyLib;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Models.Enums;

namespace ModernTarkov.Server;

internal static class MarketPaging
{
    internal static void Install(Harmony harmony)
    {
        var search = AccessTools.DeclaredMethod(typeof(RagfairController), "GetOffers", [typeof(MongoId), typeof(SearchRequestData)]);
        var sort = AccessTools.DeclaredMethod(typeof(RagfairSortHelper), "SortOffers", [typeof(List<RagfairOffer>), typeof(RagfairSort), typeof(int)]);
        if (search?.ReturnType != typeof(GetOffersResult) || search.IsStatic ||
            sort?.ReturnType != typeof(List<RagfairOffer>) || sort.IsStatic || Harmony.GetPatchInfo(sort)?.Owners.Count > 0)
            throw new InvalidOperationException("Unexpected market sort.");
        harmony.Patch(search, transpiler: new HarmonyMethod(typeof(MarketPaging), nameof(ReplaceSort)));
    }

    private static IEnumerable<CodeInstruction> ReplaceSort(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        var sort = AccessTools.DeclaredMethod(typeof(RagfairSortHelper), "SortOffers",
            [typeof(List<RagfairOffer>), typeof(RagfairSort), typeof(int)]);
        var call = code.Single(i => i.Calls(sort));
        var paginate = AccessTools.DeclaredMethod(typeof(RagfairController), "PaginateOffers",
            [typeof(SearchRequestData), typeof(GetOffersResult)]);
        if (!code.Skip(code.IndexOf(call)).Any(i => i.Calls(paginate)))
            throw new InvalidOperationException("Expected pagination after sorting.");
        code.Insert(code.IndexOf(call), new CodeInstruction(OpCodes.Ldarg_2).MoveLabelsFrom(call));
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.DeclaredMethod(typeof(MarketPaging), nameof(Sort));
        return code;
    }

    // SPT assigns sequential InternalId immediately before sorting. Keep the full length
    // for OffersCount and leave the final page extraction to the controller.
    internal static List<RagfairOffer> Sort(RagfairSortHelper helper, List<RagfairOffer> offers,
        RagfairSort sort, int direction, SearchRequestData request)
    {
        if (helper.GetType() != typeof(RagfairSortHelper) || request.BuildCount != 0)
            return helper.SortOffers(offers, sort, direction);
        if (sort == RagfairSort.ID)
        {
            for (var i = 0; i < offers.Count; i++)
                if (offers[i].InternalId != i + 1) return helper.SortOffers(offers, sort, direction);
            if (direction == 1) offers.Reverse();
            return offers;
        }

        var limit = request.Limit ?? 15;
        long k = ((long)(request.Page ?? 0) + 1) * limit;
        if (sort != RagfairSort.PRICE || limit <= 0 || k < 1 || k > 256 || k * 8 > offers.Count)
            return helper.SortOffers(offers, sort, direction);

        var best = new PriorityQueue<int, int>((int)k);
        for (int i = 0; i < offers.Count; i++)
        {
            var offer = offers[i];
            if (offer.RequirementsCost is not double price || !(price >= 0 && price <= int.MaxValue) ||
                price != Math.Truncate(price)) return helper.SortOffers(offers, sort, direction);
            int rank = direction == 1 ? (int)price : -(int)price;
            if (best.Count < k) best.Enqueue(i, rank);
            else if (best.TryPeek(out _, out var worst) && rank > worst) best.DequeueEnqueue(i, rank);
        }
        Span<int> prefix = stackalloc int[(int)k];
        int? previous = null;
        for (var i = prefix.Length - 1; i >= 0; i--)
        {
            best.TryDequeue(out var index, out var rank);
            if (previous == rank) return helper.SortOffers(offers, sort, direction);
            previous = rank;
            prefix[i] = index;
        }
        // SPT's unstable sort can choose a different offer at a tied boundary.
        var last = offers[prefix[^1]].RequirementsCost;
        var seen = false;
        foreach (var offer in offers)
            if (offer.RequirementsCost == last)
            {
                if (seen) return helper.SortOffers(offers, sort, direction);
                seen = true;
            }
        // Keep a permutation of all records even before PaginateOffers runs.
        for (int i = 0; i < prefix.Length; i++)
        {
            int from = prefix[i];
            if (from == i) continue;
            (offers[i], offers[from]) = (offers[from], offers[i]);
            int moved = prefix[(i + 1)..].IndexOf(i);
            if (moved >= 0) prefix[i + 1 + moved] = from;
        }
        return offers;
    }
}
