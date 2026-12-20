using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Services;
using SPTarkov.Server.Core.Utils;

namespace ModernTarkov.Server;

internal static class MarketPriceIndex
{
    private static FieldInfo holderField = null!, templatesField = null!, offersField = null!;
    private static MethodInfo lookup = null!, byTemplate = null!;

    internal static void Install(Harmony harmony)
    {
        holderField = Field<RagfairOfferService, RagfairOfferHolder>("<ragfairOfferHolder>P");
        templatesField = Field<RagfairOfferHolder, ConcurrentDictionary<MongoId, HashSet<MongoId>>>("_offersByTemplate");
        offersField = Field<RagfairOfferHolder, ConcurrentDictionary<MongoId, RagfairOffer>>("_offersById");
        lookup = Method<RagfairOfferService>("GetOffersOfType", typeof(IEnumerable<RagfairOffer>), typeof(MongoId));
        byTemplate = Method<RagfairOfferHolder>("GetOffersByTemplate", typeof(IEnumerable<RagfairOffer>), typeof(MongoId));
        var add = Method<RagfairOfferHolder>("AddOfferByTemplates", typeof(bool), typeof(MongoId), typeof(MongoId));
        var remove = Method<RagfairOfferHolder>("RemoveOffer", typeof(void), typeof(MongoId), typeof(bool));
        var price = Method<RagfairController>("GetItemMinAvgMaxFleaPriceValues", typeof(GetItemPriceResult),
            typeof(GetMarketPriceRequestData), typeof(bool));

        // The dictionary is concurrent, but its individual template ID sets are not.
        harmony.Patch(add, transpiler: new HarmonyMethod(typeof(MarketPriceIndex), nameof(ProtectAdds)));
        harmony.Patch(remove, transpiler: new HarmonyMethod(typeof(MarketPriceIndex), nameof(ProtectRemoval)));
        harmony.Patch(price, transpiler: new HarmonyMethod(typeof(MarketPriceIndex), nameof(IndexPriceRead)));
    }

    private static FieldInfo Field<T, TValue>(string name)
    {
        var field = AccessTools.DeclaredField(typeof(T), name);
        return field?.FieldType == typeof(TValue) && !field.IsStatic ? field : throw new MissingFieldException(name);
    }

    private static MethodInfo Method<T>(string name, Type result, params Type[] args)
    {
        var method = AccessTools.DeclaredMethod(typeof(T), name, args);
        if (method?.ReturnType != result || method.IsStatic || Harmony.GetPatchInfo(method)?.Owners.Any(
                owner => owner != ModMetadata.Id + ".market-model") == true)
            throw new InvalidOperationException($"Unexpected or customized {typeof(T).Name}.{name}");
        return method;
    }

    private static void Replace(CodeInstruction instruction, string replacement)
    {
        instruction.opcode = OpCodes.Call;
        instruction.operand = AccessTools.DeclaredMethod(typeof(MarketPriceIndex), replacement);
    }

    private static IEnumerable<CodeInstruction> ProtectAdds(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var add = AccessTools.DeclaredMethod(typeof(HashSet<MongoId>), "Add", [typeof(MongoId)]);
        var calls = code.FindAll(i => i.Calls(add));
        if (calls.Count != 2) throw new InvalidOperationException("Unexpected template ID insertion.");
        foreach (var call in calls) Replace(call, nameof(Add));
        return code;
    }

    private static IEnumerable<CodeInstruction> ProtectRemoval(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var remove = AccessTools.DeclaredMethod(typeof(HashSet<MongoId>), "Remove", [typeof(MongoId)]);
        var template = code.Single(i => i.LoadsField(templatesField));
        var call = code.Skip(code.IndexOf(template) + 1).TakeWhile(i => i.opcode != OpCodes.Ldfld)
            .Single(i => i.Calls(remove));
        Replace(call, nameof(Remove));
        return code;
    }

    private static IEnumerable<CodeInstruction> IndexPriceRead(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        Replace(code.Single(i => i.Calls(lookup)), nameof(Read));
        return code;
    }

    internal static void InstallAggregation(Harmony harmony)
    {
        var aggregate = Method<RagfairController>("GetAveragePriceFromOffers", typeof(double),
            typeof(IEnumerable<RagfairOffer>), typeof(MinMax<double>), typeof(bool));
        harmony.Patch(aggregate, transpiler: new HarmonyMethod(typeof(MarketPriceIndex), nameof(ReusePredicate)));
    }

    private static IEnumerable<CodeInstruction> ReusePredicate(IEnumerable<CodeInstruction> source, ILGenerator generator)
    {
        var code = source.ToList();
        var predicate = code.Single(i => i.opcode == OpCodes.Ldftn && i.operand is MethodInfo m &&
            m.Name.StartsWith("<GetAveragePriceFromOffers>b__", StringComparison.Ordinal) &&
            m.GetParameters() is [var arg] && arg.ParameterType == typeof(OfferRequirement) && m.ReturnType == typeof(bool));
        var start = code.IndexOf(predicate) - 1;
        if (code[start].opcode != OpCodes.Ldarg_0 || code[start + 2].operand is not ConstructorInfo ctor ||
            ctor.DeclaringType != typeof(Func<OfferRequirement, bool>))
            throw new InvalidOperationException("Unexpected price aggregation predicate.");
        var local = generator.DeclareLocal(ctor.DeclaringType);
        var initialize = code.GetRange(start, 3);
        initialize.Add(new CodeInstruction(OpCodes.Stloc, local));
        code.RemoveRange(start, 3);
        code.Insert(start, new CodeInstruction(OpCodes.Ldloc, local));
        code.InsertRange(0, initialize);
        return code;
    }

    private static bool Add(HashSet<MongoId> ids, MongoId id) { lock (ids) return ids.Add(id); }
    private static bool Remove(HashSet<MongoId> ids, MongoId id) { lock (ids) return ids.Remove(id); }

    private static IEnumerable<RagfairOffer>? Read(RagfairOfferService service, MongoId template)
    {
        if (service.GetType() != typeof(RagfairOfferService) ||
            holderField.GetValue(service) is not RagfairOfferHolder holder || holder.GetType() != typeof(RagfairOfferHolder) ||
            Harmony.GetPatchInfo(lookup)?.Owners.Count > 0 || Harmony.GetPatchInfo(byTemplate)?.Owners.Count > 0)
            return service.GetOffersOfType(template);

        var templates = (ConcurrentDictionary<MongoId, HashSet<MongoId>>)templatesField.GetValue(holder)!;
        if (!templates.TryGetValue(template, out var ids)) return null;
        // SPT uses "if min ... else if max". Even integral prices must keep the original order.
        var matches = MarketReadModel.Ordered(service, template);
        if (matches == null) return service.GetOffersOfType(template);
        var offers = (ConcurrentDictionary<MongoId, RagfairOffer>)offersField.GetValue(holder)!;
        lock (ids)
        {
            if (ids.Count == matches.Count && matches.TrueForAll(offer => ids.Contains(offer.Id) &&
                offers.TryGetValue(offer.Id, out var live) && ReferenceEquals(offer, live)))
                return matches;
        }
        return service.GetOffersOfType(template);
    }
}
