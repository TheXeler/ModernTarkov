using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using BepInEx.Bootstrap;
using EFT.InventoryLogic;
using EFT.Quests;
using EFT.UI;
using HarmonyLib;

namespace ModernTarkovProbe
{
    internal static class TraderTiming
    {
        private enum Metric { Avatar, Icons, Count, HandIn, Condition, Items, Inventory, Total }
        private static readonly Dictionary<MethodBase, Metric> Metrics = new Dictionary<MethodBase, Metric>();
        [ThreadStatic] private static Batch current;

        private sealed class Batch
        {
            internal readonly int[] Calls = new int[(int)Metric.Total];
            internal readonly long[] Ticks = new long[(int)Metric.Total];
            internal TimingSpan Span;
        }

        private struct Sample
        {
            internal Batch Batch;
            internal Metric Metric;
            internal long Start;
        }

        private static MethodInfo Require(Type type, string name, Type result, bool isStatic, params Type[] args)
        {
            var m = AccessTools.DeclaredMethod(type, name, args);
            if (m == null || m.ReturnType != result || m.IsStatic != isStatic)
                throw new MissingMethodException(type.FullName, name);
            return m;
        }

        private static void Watch(Harmony harmony, MethodInfo method, Metric metric)
        {
            Metrics[method] = metric;
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(TraderTiming), nameof(StartSample)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(TraderTiming), nameof(EndSample)) { priority = Priority.Last });
        }

        internal static bool Install(Harmony harmony)
        {
            foreach (var method in new[] {
                Require(typeof(MerchantsList), "Show", typeof(void), false, typeof(IEnumerable<TraderClass>),
                    typeof(AbstractQuestControllerClass), typeof(AbstractAchievementControllerClass),
                    typeof(InventoryController), typeof(EFT.HealthSystem.IHealthController), typeof(ISession), typeof(EFT.Profile)),
                Require(typeof(TraderScreensGroup), "method_4", typeof(void), false),
                Require(typeof(QuestsListView), "UpdateVisibility", typeof(void), false)
            })
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(TraderTiming), nameof(BeginBatch)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(TraderTiming), nameof(EndBatch)) { priority = Priority.Last });

            Watch(harmony, Require(typeof(TraderAvatar), "Show", typeof(void), false, typeof(EFT.Profile.TraderInfo),
                typeof(AbstractQuestControllerClass)), Metric.Avatar);
            Watch(harmony, Require(typeof(TraderAvatar), "method_0", typeof(void), false), Metric.Icons);
            Watch(harmony, Require(typeof(QuestBookClass), "GetQuestsCount", typeof(int), false,
                typeof(string), typeof(EQuestStatus)), Metric.Count);
            Watch(harmony, Require(typeof(GClass3999<QuestClass>), "GetItemsForCondition", typeof(Item[]), true,
                typeof(Inventory), typeof(ConditionItem)), Metric.Items);
            Watch(harmony, Require(typeof(Inventory), "GetPlayerItems", typeof(IEnumerable<Item>), false,
                typeof(EPlayerItems)), Metric.Inventory);
            return true;
        }

        internal static bool InstallIcons(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue("Tyfon.UIFixes", out var plugin)) return false;
            var type = plugin.Instance.GetType().Assembly.GetType("UIFixes.TraderAvatarPatches", true);
            Watch(harmony, Require(type, "QuestHandInAvailable", typeof(bool), true,
                typeof(IEnumerable<QuestClass>), typeof(Inventory)), Metric.HandIn);
            Watch(harmony, Require(type, "ConditionHandInAvailable", typeof(bool), true,
                typeof(Condition), typeof(Inventory)), Metric.Condition);
            return true;
        }

        private static void BeginBatch(MethodBase __originalMethod, out Batch __state)
        {
            __state = null;
            if (current != null) return;
            var span = Plugin.Report?.Timing?.Begin("trader_batch",
                __originalMethod.DeclaringType.Name + "." + __originalMethod.Name) ?? default;
            if (span.IsActive) current = __state = new Batch { Span = span };
        }

        private static void StartSample(MethodBase __originalMethod, out Sample __state)
        {
            __state = default;
            if (current == null || !Metrics.TryGetValue(__originalMethod, out var metric)) return;
            __state = new Sample { Batch = current, Metric = metric, Start = Stopwatch.GetTimestamp() };
        }

        private static void EndSample(Sample __state)
        {
            if (__state.Batch == null) return;
            var index = (int)__state.Metric;
            __state.Batch.Ticks[index] += Stopwatch.GetTimestamp() - __state.Start;
            __state.Batch.Calls[index]++;
        }

        private static void EndBatch(Batch __state, Exception __exception)
        {
            if (__state == null) return;
            current = null;
            var end = Plugin.Report?.Timing?.Stamp();
            var summary = new StringBuilder(__exception == null ? "ok" : "exception");
            // Inclusive parent/child durations. Inventory counts calls, not lazy enumerator work.
            for (int i = 0; i < (int)Metric.Total; ++i)
            {
                if (__state.Calls[i] == 0) continue;
                summary.Append(' ').Append((Metric)i).Append('=').Append(__state.Calls[i]);
                if (i != (int)Metric.Inventory)
                    summary.Append('/').Append((__state.Ticks[i] * 1000d / Stopwatch.Frequency)
                        .ToString("F3", CultureInfo.InvariantCulture));
            }
            __state.Span.End(summary.ToString(), end);
        }

        internal static bool InstallSale(Harmony harmony)
        {
            var trader = typeof(TraderAssortmentControllerClass);
            var callback = AccessTools.Inner(trader, "Class2062") ?? throw new MissingMemberException("Class2062");
            foreach (var method in new[] {
                Require(trader, "PrepareToSell", typeof(void), false, typeof(Item), typeof(LocationInGrid)),
                Require(trader, "QuickFindTradingAppropriatePlace", typeof(bool), false, typeof(Item), typeof(Comfort.Common.Callback)),
                Require(trader, "Sell", typeof(void), false),
                Require(trader, "ClearSellItems", typeof(void), false),
                Require(callback, "method_0", typeof(void), false, typeof(Comfort.Common.IResult)),
                Require(typeof(TraderDealScreen), "method_5", typeof(void), false, typeof(ETradeMode)),
                Require(typeof(TraderDealScreen), "method_6", typeof(void), false, typeof(bool), typeof(bool)),
                Require(typeof(TraderDealScreen), "method_12", typeof(void), false)
            })
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(TraderTiming), nameof(BeginSale)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(TraderTiming), nameof(EndSale)) { priority = Priority.Last });
            return true;
        }

        private static void BeginSale(MethodBase __originalMethod, out TimingSpan __state)
        {
            var subject = __originalMethod.Name;
            if (subject == "method_0") subject = "SaleCallback";
            if (subject == "method_5") subject = "SwitchMode";
            if (subject == "method_12") subject = "ShowTradePanel";
            if (subject == "method_6") subject = "RebuildTradeGrids";
            __state = Plugin.Report?.Timing?.Begin("trade_stage", subject) ?? default;
        }

        private static void EndSale(TimingSpan __state, Exception __exception) =>
            __state.End(__exception == null ? "ok" : "exception");
    }
}
