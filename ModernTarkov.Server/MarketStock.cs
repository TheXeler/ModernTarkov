using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Eft.Ragfair;

namespace ModernTarkov.Server;

internal static class MarketStock
{
    // Never retain player limits or quantities. Only share positions in the exact same stock list.
    [ThreadStatic] private static Scope? active;
    private static readonly ConditionalWeakTable<List<Item>, Shared> SharedIndexes = new();
    private static bool share;
    private sealed class Shared
    {
        internal volatile Positions? Current;
    }
    private sealed record Positions(List<Item>.Enumerator Version, Dictionary<MongoId, int> Slots)
    {
        internal bool Current()
        {
            var check = Version;
            try { return check.MoveNext(); }
            catch (InvalidOperationException) { return false; }
        }
    }
    // Reuse empty buckets only. Do not keep traders, items or snapshots across requests.
    private static readonly Stack<Dictionary<MongoId, Item>> Pool = new();

    internal static void Install(Harmony harmony, bool shareIndexes)
    {
        share = shareIndexes;
        var type = typeof(RagfairController);
        var search = AccessTools.DeclaredMethod(type, "GetOffers", [typeof(MongoId), typeof(SearchRequestData)]);
        if (search?.ReturnType != typeof(GetOffersResult) || search.IsStatic)
            throw new MissingMethodException("Unexpected ragfair search signature.");
        foreach (var (name, parameters) in new[]
        {
            ("SetTraderOfferStackSize", new[] { typeof(RagfairOffer) }),
            ("SetTraderOfferPurchaseLimits", new[] { typeof(RagfairOffer), typeof(SptProfile) })
        })
        {
            var reader = AccessTools.DeclaredMethod(type, name, parameters);
            if (reader?.ReturnType != typeof(void) || reader.IsStatic || Harmony.GetPatchInfo(reader)?.Owners.Count > 0)
                throw new MissingMethodException($"Unexpected or customized {name}.");
            harmony.Patch(reader, transpiler: new HarmonyMethod(typeof(MarketStock), nameof(ReplaceLookup)));
        }
        harmony.Patch(search, prefix: new HarmonyMethod(typeof(MarketStock), nameof(Begin)),
            finalizer: new HarmonyMethod(typeof(MarketStock), nameof(End)));
    }

    private static void Begin(out Scope? __state)
    {
        __state = active;
        active = new Scope();
    }

    private static void End(Scope? __state)
    {
        var finished = active;
        active = __state;
        if (finished != __state) finished?.Release();
    }

    private static IEnumerable<CodeInstruction> ReplaceLookup(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        var call = code.Single(i => i.operand is MethodInfo m && m.DeclaringType == typeof(Enumerable) &&
            m.Name == "FirstOrDefault" && m.ReturnType == typeof(Item) &&
            m.GetParameters() is [_, var predicate] && predicate.ParameterType == typeof(Func<Item, bool>));
        var index = code.IndexOf(call);
        if (code[index - 2].opcode != OpCodes.Ldftn || code[index - 2].operand is not MethodInfo filter ||
            filter.Name != $"<{original.Name}>b__0" || code[index - 1].opcode != OpCodes.Newobj)
            throw new InvalidOperationException("Unexpected assortment predicate.");
        // Leave trader resolution, purchase records, warnings and quantity updates in SPT.
        code.Insert(index, new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(call));
        call.operand = AccessTools.DeclaredMethod(typeof(MarketStock), nameof(Find));
        return code;
    }

    private static Item? Find(IEnumerable<Item> source, Func<Item, bool> predicate, RagfairOffer offer)
    {
        if (active == null || source is not List<Item> items || items.Count < 32)
            return source.FirstOrDefault(predicate);
        return active.Get(items, offer.Items![0].Id);
    }

    private sealed class Scope
    {
        private readonly Dictionary<List<Item>, Index> traders = new();

        internal Item? Get(List<Item> items, MongoId id)
        {
            if (!traders.TryGetValue(items, out var index) || !index.Current())
            {
                index?.Release();
                traders[items] = index = new Index(items);
            }
            return index.Find(items, id);
        }

        internal void Release()
        {
            foreach (var index in traders.Values) index.Release();
        }
    }

    private sealed class Index(List<Item> source)
    {
        private readonly List<Item>.Enumerator version = source.GetEnumerator();
        private readonly Shared? shared = share && source.Count is >= 128 and <= 32768
            ? SharedIndexes.GetValue(source, _ => new Shared()) : null;
        private Item? last;
        private int scanned;
        private Dictionary<MongoId, Item>? entries;

        internal bool Current()
        {
            // A copy of the enumerator checks List's mutation version, including same-size replacements.
            var check = version;
            try { return check.MoveNext(); }
            catch (InvalidOperationException) { return false; }
        }

        internal void Release()
        {
            var table = entries;
            entries = null;
            if (table == null || table.EnsureCapacity(0) > 8192) return;
            table.Clear();
            lock (Pool)
                if (Pool.Count < 8) Pool.Push(table);
        }

        internal Item? Find(List<Item> items, MongoId id)
        {
            if (last != null && last.Id == id) return last;
            if (entries != null) return entries.GetValueOrDefault(id);
            if (shared?.Current is { } existing && existing.Current() &&
                existing.Slots.TryGetValue(id, out var slot) && slot < items.Count && items[slot].Id == id)
                return last = items[slot];
            // Avoid paying for a whole dictionary when a page has only one offer from this trader.
            if (scanned < items.Count * 2)
            {
                foreach (var item in items)
                {
                    scanned++;
                    if (item.Id == id) return last = item;
                }
                return null;
            }
            if (shared != null)
            {
                var slots = new Dictionary<MongoId, int>(items.Count);
                int offset = 0;
                foreach (var item in items) slots.TryAdd(item.Id, offset++);
                var fresh = new Positions(version, slots);
                if (fresh.Current()) shared.Current = fresh;
                return slots.TryGetValue(id, out var position) ? items[position] : null;
            }
            lock (Pool)
                Pool.TryPop(out entries);
            entries ??= new Dictionary<MongoId, Item>(items.Count);
            entries.EnsureCapacity(items.Count);
            foreach (var item in items)
                entries.TryAdd(item.Id, item); // FirstOrDefault uses the first occurrence.
            return entries.GetValueOrDefault(id);
        }
    }
}
