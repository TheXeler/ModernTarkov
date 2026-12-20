using System.Reflection.Emit;
using System.Text.Json;
using HarmonyLib;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Services;

namespace ModernTarkov.Server;

internal static class FleaFees
{
    internal static void Install(Harmony harmony)
    {
        var method = AccessTools.DeclaredMethod(typeof(RagfairController), "ChargePlayerTaxFee",
            [typeof(MongoId), typeof(Item), typeof(PmcData), typeof(double), typeof(int),
                typeof(AddOfferRequestData), typeof(ItemEventRouterResponse)]);
        if (method?.ReturnType != typeof(bool) || method.IsStatic)
            throw new MissingMethodException("Unexpected ChargePlayerTaxFee signature.");
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(FleaFees), nameof(UseListing)));
    }

    // Replace only the lookup. SPT still owns the fees switch, payment, errors and profile mutation.
    private static IEnumerable<CodeInstruction> UseListing(IEnumerable<CodeInstruction> source)
    {
        var original = AccessTools.DeclaredMethod(typeof(RagfairTaxService), "GetStoredClientOfferTaxValueById",
            [typeof(MongoId)]);
        if (original?.ReturnType != typeof(StorePlayerOfferTaxAmountRequestData) || original.IsStatic)
            throw new MissingMethodException("Unexpected ragfair tax lookup.");
        var code = source.ToList();
        var lookup = code.Single(instruction => instruction.Calls(original));
        var index = code.IndexOf(lookup);
        var start = new CodeInstruction(OpCodes.Ldarg_2).MoveLabelsFrom(lookup);
        code.InsertRange(index, [start, new(OpCodes.Ldarg_3), new(OpCodes.Ldarg_S, (byte)4),
            new(OpCodes.Ldarg_S, (byte)5), new(OpCodes.Ldarg_S, (byte)6)]);
        lookup.opcode = OpCodes.Call;
        lookup.operand = AccessTools.DeclaredMethod(typeof(FleaFees), nameof(Resolve));
        return code;
    }

    private static StorePlayerOfferTaxAmountRequestData? Resolve(RagfairTaxService service, MongoId id,
        Item item, PmcData profile, double price, int count, AddOfferRequestData request)
    {
        if (request.ExtensionData == null || !request.ExtensionData.TryGetValue(VersionProtocol.FeeField, out var raw))
            return service.GetStoredClientOfferTaxValueById(id);

        // Never consult a previous listing's cached fee for a combined command.
        // Returning null selects SPT's normal server calculation for invalid or stale quotes.
        if (raw is not JsonElement quote || item.Id != id ||
            !ValidQuote(quote, id.ToString(), item.Template.ToString(), count, out var fee))
            return null;

        var calculated = service.CalculateTax(item, profile, price, count, request.SellInOnePiece ?? false);
        // EFT rounds up. A client quote may never lower the server's calculated charge.
        var charge = fee == Math.Ceiling(calculated) ? fee : calculated;
        return new StorePlayerOfferTaxAmountRequestData
        {
            Id = id, Tpl = item.Template, Count = count,
            Fee = charge
        };
    }

    internal static bool ValidQuote(JsonElement quote, string id, string template, int count, out int fee)
    {
        fee = 0;
        return quote.ValueKind == JsonValueKind.Object &&
            quote.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String &&
            VersionProtocol.IsCompatible(version.GetString()) &&
            quote.TryGetProperty("id", out var item) && item.ValueKind == JsonValueKind.String && item.ValueEquals(id) &&
            quote.TryGetProperty("tpl", out var tpl) && tpl.ValueKind == JsonValueKind.String && tpl.ValueEquals(template) &&
            quote.TryGetProperty("count", out var amount) && amount.ValueKind == JsonValueKind.Number &&
            amount.TryGetInt32(out var quantity) && quantity > 0 && quantity == count &&
            quote.TryGetProperty("fee", out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out fee) && fee >= 0;
    }
}
