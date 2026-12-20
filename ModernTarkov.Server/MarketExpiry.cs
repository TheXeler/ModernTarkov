using System.Reflection.Emit;
using HarmonyLib;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Utils;

namespace ModernTarkov.Server;

internal static class MarketExpiry
{
    internal static void Install(Harmony harmony)
    {
        var sweep = AccessTools.DeclaredMethod(typeof(RagfairOfferHolder), "FlagExpiredOffersAfterDate", [typeof(long)]);
        var stale = AccessTools.DeclaredMethod(typeof(RagfairOfferExtensions), "IsStale", [typeof(RagfairOffer), typeof(long)]);
        if (sweep?.ReturnType != typeof(void) || sweep.IsStatic || stale?.ReturnType != typeof(bool) ||
            !stale.IsStatic || Harmony.GetPatchInfo(sweep)?.Owners.Count > 0 || Harmony.GetPatchInfo(stale)?.Owners.Count > 0)
            throw new InvalidOperationException("Unexpected expiry checks.");
        harmony.Patch(sweep, transpiler: new HarmonyMethod(typeof(MarketExpiry), nameof(Filter)));
    }

    private static IEnumerable<CodeInstruction> Filter(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        var read = AccessTools.DeclaredMethod(typeof(RagfairOfferHolder), "GetOffers", Type.EmptyTypes);
        if (read?.ReturnType != typeof(List<RagfairOffer>) || read.IsStatic)
            throw new MissingMethodException("GetOffers");
        var call = code.Single(i => i.Calls(read));
        code.InsertRange(code.IndexOf(call) + 1, [new(OpCodes.Ldarg_1),
            new(OpCodes.Call, AccessTools.DeclaredMethod(typeof(MarketExpiry), nameof(Due)))]);
        return code;
    }

    // Renewals change EndTime in place and sell-outs may precede the deadline. Test both
    // live fields before scheduling parallel work. SPT still rechecks and marks every candidate.
    internal static List<RagfairOffer> Due(List<RagfairOffer> offers, long timestamp)
    {
        if (offers.Count < 256) return offers;
        var candidates = new List<RagfairOffer>();
        foreach (var offer in offers)
            if (offer.IsStale(timestamp))
                candidates.Add(offer);
        return candidates;
    }
}
