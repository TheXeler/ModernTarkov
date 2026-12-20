using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Services;

namespace ModernTarkov.Server;

internal static class TradeInventory
{
    [ThreadStatic] private static Index? current;
    private sealed record Index(List<Item> Source, Dictionary<MongoId, Item> Items);

    internal static void Install(Harmony harmony)
    {
        var service = typeof(PaymentService);
        var build = AccessTools.DeclaredMethod(service, "GetItemInStashCache", [typeof(List<Item>), typeof(MongoId)]);
        var locate = AccessTools.DeclaredMethod(service, "GetItemLocation", [typeof(MongoId), typeof(List<Item>), typeof(MongoId)]);
        if (build == null || locate == null || build.IsStatic || locate.IsStatic || !locate.ReturnType.IsEnum ||
            build.ReturnType != typeof(IReadOnlyDictionary<,>).MakeGenericType(typeof(MongoId), locate.ReturnType) ||
            Harmony.GetPatchInfo(build)?.Owners.Count > 0 || Harmony.GetPatchInfo(locate)?.Owners.Count > 0)
            throw new InvalidOperationException("Unexpected or customized payment inventory lookup.");
        harmony.Patch(locate, transpiler: new HarmonyMethod(typeof(TradeInventory), nameof(ReplaceFind)));
        harmony.Patch(build, prefix: new HarmonyMethod(typeof(TradeInventory), nameof(Begin)),
            finalizer: new HarmonyMethod(typeof(TradeInventory), nameof(End)));
    }

    private static void Begin(List<Item> __0, out Index? __state)
    {
        __state = current;
        current = null;
        if (__0.Count < 32) return;
        var byId = new Dictionary<MongoId, Item>(__0.Count);
        foreach (var item in __0)
            byId.TryAdd(item.Id, item);
        current = new Index(__0, byId);
    }

    private static void End(Index? __state) => current = __state;

    private static IEnumerable<CodeInstruction> ReplaceFind(IEnumerable<CodeInstruction> source)
    {
        var code = source.ToList();
        var call = code.Single(i => i.operand is MethodInfo m && m.DeclaringType == typeof(Enumerable) &&
            m.Name == "FirstOrDefault" && m.ReturnType == typeof(Item) &&
            m.GetParameters() is [_, var p] && p.ParameterType == typeof(Func<Item, bool>));
        var index = code.IndexOf(call);
#if SPT41
        // Keep SPT's iterative traversal and cycle checks. Replace only the current ID lookup.
        if (index != 22 || code[8].opcode != OpCodes.Ldarg_2 || code[9].opcode != OpCodes.Ldloc_0 ||
            code[16].operand is not MethodInfo predicate || predicate.Name != "<GetItemLocation>b__0" ||
            code[6].operand is not FieldInfo id || id.Name != "currentId" || id.FieldType != typeof(MongoId) ||
            id.DeclaringType != predicate.DeclaringType || code[index + 1].opcode != OpCodes.Stloc_2)
            throw new InvalidOperationException("Unexpected iterative payment item predicate.");
        code.RemoveRange(10, index - 10);
        code.Insert(10, new CodeInstruction(OpCodes.Ldfld, id));
#else
        if (index != 9 || code[index - 2].operand is not MethodInfo predicate || predicate.Name != "<GetItemLocation>b__0" ||
            code[index + 1].opcode != OpCodes.Stloc_1 || code[index - 4].opcode != OpCodes.Ldarg_2)
            throw new InvalidOperationException("Unexpected payment item predicate.");
        // Avoid allocating a closure on every recursive visit to a parent container.
        code.RemoveRange(0, index);
        code.InsertRange(0, [new(OpCodes.Ldarg_2), new(OpCodes.Ldarg_1)]);
#endif
        call.operand = AccessTools.DeclaredMethod(typeof(TradeInventory), nameof(Find));
        return code;
    }

    private static Item? Find(List<Item> items, MongoId id)
    {
        if (current != null && ReferenceEquals(items, current.Source)) return current.Items.GetValueOrDefault(id);
        foreach (var item in items)
            if (item.Id == id) return item;
        return null;
    }
}
