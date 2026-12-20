using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Comfort.Common;
using EFT.InventoryLogic;
using EFT.Quests;
using EFT.UI;
using HarmonyLib;

namespace ModernTarkov
{
    internal static class QuestInventoryQueries
    {
        private const EPlayerItems QuestItems = EPlayerItems.AllExceptHideoutStashes;
        [ThreadStatic] private static Refresh current;
        private static long inventoryRevision;
        private static int inventoryWriters;

        private static Func<Item, bool> validAddress;
        private static Func<Item, ConditionItem, GInterface447, bool> matchesTemplate;
        private static Func<Inventory, ConditionItem, Item, bool> matchesDurability;
        private static Func<Item, ConditionItem, bool> matchesFoundInRaid;
        private static Func<Item, bool> hasVitalParts;
        private static Func<Item, ConditionItem, bool> matchesEncoding;

        internal static void Install(Harmony harmony)
        {
            var controller = typeof(QuestClass).Assembly.GetType("QuestControllerAbstractClass", true)
                .MakeGenericType(typeof(QuestClass));
            validAddress = Stock<Func<Item, bool>>(controller, "smethod_0");
            matchesTemplate = Stock<Func<Item, ConditionItem, GInterface447, bool>>(controller, "smethod_1");
            matchesDurability = Stock<Func<Inventory, ConditionItem, Item, bool>>(controller, "smethod_2");
            matchesFoundInRaid = Stock<Func<Item, ConditionItem, bool>>(controller, "smethod_3");
            hasVitalParts = Stock<Func<Item, bool>>(controller, "smethod_4");
            matchesEncoding = Stock<Func<Item, ConditionItem, bool>>(controller, "smethod_5");

            var query = Required(controller, "GetItemsForConditionIEnumerable", typeof(Inventory), typeof(ConditionItem));
            if (query.ReturnType != typeof(IEnumerable<Item>))
                throw new MissingMethodException(controller.FullName, query.Name);
            harmony.Patch(query, Hook(nameof(ReplaceQuery)));

            var local = typeof(LocalQuestControllerClass);
            foreach (var name in new[] { nameof(LocalQuestControllerClass.AcceptQuest),
                nameof(LocalQuestControllerClass.HandoverItem), nameof(LocalQuestControllerClass.FinishQuest) })
            {
                var method = Required(local, name);
                var stateMachine = method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                    ?? throw new MissingMethodException(local.FullName, name);
                harmony.Patch(Required(stateMachine, "MoveNext"), Hook(nameof(BeginRefresh)), finalizer: Hook(nameof(EndRefresh)));
            }

            // These writes change the items yielded by the grids, slots and magazine stacks.
            PatchWrites(harmony, typeof(GClass3120), "Add", "Remove");
            PatchWrites(harmony, typeof(StashGridClass), "RemoveAll");
            PatchWrites(harmony, typeof(Slot), "method_6", "RemoveItemInternal", "ChangeContainedItemDirectly");
            PatchWrites(harmony, typeof(StackSlot), "Add", "Remove", "AddAtPosition");
        }

        // Only share across a synchronous UI pass. A different screen (or the next refresh)
        // must see its own inventory, even when it is opened in the same frame.
        internal static void InstallTraderRefresh(Harmony harmony)
        {
            var list = AccessTools.DeclaredMethod(typeof(MerchantsList), "Show", new[]
            {
                typeof(IEnumerable<TraderClass>), typeof(AbstractQuestControllerClass),
                typeof(AbstractAchievementControllerClass), typeof(InventoryController),
                typeof(EFT.HealthSystem.IHealthController), typeof(ISession), typeof(EFT.Profile)
            });
            var cards = AccessTools.DeclaredMethod(typeof(TraderScreensGroup), "method_4", Type.EmptyTypes);
            var tasks = AccessTools.DeclaredMethod(typeof(QuestsListView), "UpdateVisibility", Type.EmptyTypes);
            foreach (var method in new[] { list, cards, tasks })
            {
                if (method?.ReturnType != typeof(void) || method.IsStatic)
                    throw new MissingMethodException("Unexpected trader refresh signature.");
                harmony.Patch(method, Hook(nameof(BeginRefresh)), finalizer: Hook(nameof(EndRefresh)));
            }
        }

        private static MethodInfo Required(Type type, string name, params Type[] arguments) =>
            AccessTools.DeclaredMethod(type, name, arguments.Length == 0 ? null : arguments)
                ?? throw new MissingMethodException(type.FullName, name);

        private static T Stock<T>(Type type, string name) where T : Delegate =>
            (T)Required(type, name).CreateDelegate(typeof(T));

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(QuestInventoryQueries), name);

        private static void PatchWrites(Harmony harmony, Type type, params string[] methods)
        {
            foreach (var name in methods)
                harmony.Patch(Required(type, name), Hook(nameof(BeginWrite)), finalizer: Hook(nameof(EndWrite)));
        }

        private static void BeginWrite(out bool __state)
        {
            Interlocked.Increment(ref inventoryWriters);
            Interlocked.Increment(ref inventoryRevision);
            __state = true;
        }

        private static void EndWrite(bool __state)
        {
            if (__state)
                Interlocked.Decrement(ref inventoryWriters);
        }

        private static void BeginRefresh(out bool __state)
        {
            __state = current == null;
            if (__state)
                current = new Refresh();
        }

        private static void EndRefresh(bool __state)
        {
            if (!__state) return;
            var finished = current;
            current = null;
            if (finished != null && finished.Queries > 0 && Plugin.HasMarketDiagnostic)
                Plugin.ReportMarket($"inventory_queries queries={finished.Queries} snapshots={finished.Builds} hits={finished.Hits} fallback={finished.Fallbacks}");
        }

        private static bool ReplaceQuery(Inventory __0, ConditionItem __1, ref IEnumerable<Item> __result)
        {
            if (current == null || __0 == null || __1?.target == null)
                return true;

            __result = Query(__0, __1);
            return false;
        }

        private static IEnumerable<Item> Query(Inventory inventory, ConditionItem condition)
        {
            var refresh = current;
            var handbook = Singleton<GInterface447>.Instance;
            var lookup = refresh?.GetHandbook(handbook) ?? handbook;
            var snapshot = lookup == null ? null : refresh?.GetSnapshot(inventory);
            var candidates = snapshot == null
                ? FindTemplates(inventory, condition, lookup)
                : snapshot.GetCandidates(condition, lookup);

            foreach (var item in candidates)
            {
                if (matchesDurability(inventory, condition, item) && hasVitalParts(item) && matchesEncoding(item, condition))
                    yield return item;
            }
        }

        private static bool CanMatch(Item item, ConditionItem condition) =>
            item != null && validAddress(item) && matchesFoundInRaid(item, condition);

        private static IEnumerable<Item> FindTemplates(Inventory inventory, ConditionItem condition, GInterface447 handbook)
        {
            foreach (var item in inventory.GetPlayerItems(QuestItems))
            {
                if (CanMatch(item, condition) && matchesTemplate(item, condition, handbook))
                    yield return item;
            }
        }

        private sealed class Refresh
        {
            internal int Queries, Builds, Hits, Fallbacks;
            private Snapshot snapshot;
            private HandbookLookup cachedHandbook;

            internal GInterface447 GetHandbook(GInterface447 handbook)
            {
                if (!(handbook is HandbookClass concrete))
                    return handbook;

                if (cachedHandbook == null || !cachedHandbook.IsCurrent(concrete))
                    cachedHandbook = new HandbookLookup(concrete);
                return cachedHandbook;
            }

            internal Snapshot GetSnapshot(Inventory inventory)
            {
                Queries++;
                var revision = Volatile.Read(ref inventoryRevision);
                if (Volatile.Read(ref inventoryWriters) != 0)
                {
                    Fallbacks++;
                    return null;
                }
                var reuse = snapshot != null && snapshot.IsCurrent(inventory, revision);
                if (!reuse)
                {
                    snapshot = new Snapshot(inventory, revision);
                    Builds++;
                }
                if (Volatile.Read(ref inventoryWriters) != 0 || revision != Volatile.Read(ref inventoryRevision))
                {
                    Fallbacks++;
                    return null;
                }
                if (reuse) Hits++;
                return snapshot;
            }
        }

        private sealed class HandbookLookup : GInterface447
        {
            private readonly HandbookClass handbook;
            private readonly Dictionary<string, EntityNodeClass> nodes;
            private readonly Dictionary<(string Template, string Target), bool> relationships =
                new Dictionary<(string, string), bool>();

            internal HandbookLookup(HandbookClass handbook)
            {
                this.handbook = handbook;
                nodes = handbook.AllNodes;
            }

            internal bool IsCurrent(HandbookClass other) =>
                ReferenceEquals(handbook, other) && ReferenceEquals(nodes, other.AllNodes);

            public bool IsChildOf(string template, string target)
            {
                var key = (template, target);
                if (!relationships.TryGetValue(key, out var result))
                {
                    result = handbook.IsChildOf(template, target);
                    relationships.Add(key, result);
                }
                return result;
            }

            public bool IsCategory(string id) => handbook.IsCategory(id);
        }

        private sealed class Snapshot
        {
            private readonly Inventory inventory;
            private readonly long revision;
            private readonly StashItemClass stash;
            private readonly StashItemClass raidQuestItems;
            private readonly StashItemClass questStashItems;
            private readonly Item[] items;
            private readonly int[] itemGroups;
            private readonly int groupCount;

            internal Snapshot(Inventory inventory, long revision)
            {
                this.inventory = inventory;
                this.revision = revision;
                stash = inventory.Stash;
                raidQuestItems = inventory.QuestRaidItems;
                questStashItems = inventory.QuestStashItems;
                items = inventory.GetPlayerItems(QuestItems).ToArray();
                itemGroups = new int[items.Length];
                var groups = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var i = 0; i < items.Length; i++)
                {
                    var item = items[i];
                    if (item == null)
                    {
                        itemGroups[i] = -1;
                        continue;
                    }
                    var template = item.StringTemplateId;
                    if (template == null)
                    {
                        itemGroups[i] = groupCount++;
                        continue;
                    }
                    if (!groups.TryGetValue(template, out var group))
                    {
                        group = groupCount++;
                        groups.Add(template, group);
                    }
                    itemGroups[i] = group;
                }
            }

            internal bool IsCurrent(Inventory other, long version) =>
                revision == version && ReferenceEquals(inventory, other) && ReferenceEquals(stash, other.Stash) &&
                ReferenceEquals(raidQuestItems, other.QuestRaidItems) && ReferenceEquals(questStashItems, other.QuestStashItems);

            internal IEnumerable<Item> GetCandidates(ConditionItem condition, GInterface447 handbook)
            {
                // Zero represents an unchecked template. Keep the first match in original inventory order.
                var eligible = new sbyte[groupCount];
                for (var i = 0; i < items.Length; i++)
                {
                    var item = items[i];
                    if (!CanMatch(item, condition))
                        continue;

                    var group = itemGroups[i];
                    if (eligible[group] == 0)
                        eligible[group] = matchesTemplate(item, condition, handbook) ? (sbyte)1 : (sbyte)-1;
                    if (eligible[group] == 1)
                        yield return item;
                }
            }
        }
    }
}
