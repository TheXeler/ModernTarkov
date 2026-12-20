using System;
using System.Collections.Generic;
using System.Reflection;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;

namespace ModernTarkovProbe
{
    internal static class InventoryTiming
    {
        [ThreadStatic] private static int removeDepth;
        [ThreadStatic] private static int profileDepth;

        private static void Watch(Harmony harmony, Type type, string method, Type result,
            string prefix, string finalizer, params Type[] args)
        {
            var target = AccessTools.DeclaredMethod(type, method, args);
            if (target == null || target.ReturnType != result || target.IsStatic != (type == typeof(InteractionsHandlerClass)))
                throw new MissingMethodException(type.FullName, method);
            harmony.Patch(target, new HarmonyMethod(typeof(InventoryTiming), prefix),
                finalizer: new HarmonyMethod(typeof(InventoryTiming), finalizer));
        }

        internal static bool Install(Harmony harmony)
        {
            Watch(harmony, typeof(GClass2331), "UpdateProfile", typeof(void),
                nameof(EnterProfile), nameof(LeaveProfile), typeof(ProfileChangesPocoClass));
            Watch(harmony, typeof(GClass2331), "method_10", typeof(void),
                nameof(EnterRemoval), nameof(LeaveRemoval), typeof(IEnumerable<Item>), typeof(FlatItemsDataClass[]));
            Watch(harmony, typeof(InteractionsHandlerClass), "DiscardWithoutRestrictions", typeof(GStruct154<GClass3408>),
                nameof(BeginDiscard), nameof(End), typeof(Item), typeof(TraderControllerClass));
            Watch(harmony, typeof(InteractionsHandlerClass), "SetPinLockState", typeof(GStruct154<GClass3534>),
                nameof(BeginPin), nameof(End), typeof(InventoryController), typeof(Item), typeof(EItemPinLockState), typeof(bool));
            Watch(harmony, typeof(GClass3408), "RaiseEvents", typeof(void),
                nameof(BeginNotification), nameof(End), typeof(IItemOwner), typeof(CommandStatus));
            Watch(harmony, typeof(HideoutClass), "UpdateProduction", typeof(void),
                nameof(BeginUpdate), nameof(End), typeof(Dictionary<string, HideoutProductionsDataClass>));
            Watch(harmony, typeof(HideoutClass), "UpdateImprovements", typeof(void),
                nameof(BeginUpdate), nameof(End), typeof(Dictionary<string, HideoutImprovementsDataClass>));
            Watch(harmony, typeof(InventoryController), "ReportProfileUpdate", typeof(void), nameof(BeginUpdate), nameof(End));
            return true;
        }

        internal static bool InstallGrids(Harmony harmony)
        {
            Watch(harmony, typeof(TradingGridView), "Show", typeof(void), nameof(BeginStash), nameof(End),
                typeof(StashGridClass), typeof(ItemContextAbstractClass), typeof(TraderAssortmentControllerClass),
                typeof(InventoryController), typeof(ItemUiContext));
            Watch(harmony, typeof(TradingGridView), "Show", typeof(void), nameof(BeginStock), nameof(End),
                typeof(IEnumerable<Item>), typeof(ItemContextAbstractClass), typeof(TraderAssortmentControllerClass),
                typeof(InventoryController), typeof(ItemUiContext), typeof(bool));
            return true;
        }

        private static void EnterProfile(out bool __state) { profileDepth++; __state = true; }
        private static void LeaveProfile(bool __state) { if (__state) profileDepth--; }
        private static void EnterRemoval(out bool __state) { removeDepth++; __state = true; }
        private static void LeaveRemoval(bool __state) { if (__state) removeDepth--; }

        private static TimingSpan Start(string subject) =>
            Plugin.Report?.Timing?.Begin("inventory_detail", subject) ?? default;

        private static void BeginDiscard(Item __0, out TimingSpan __state) =>
            __state = removeDepth > 0 ? Start("Discard " + (__0?.GetType().Name ?? "null")) : default;

        private static void BeginPin(out TimingSpan __state) =>
            __state = removeDepth > 0 ? Start("SetPinLockState") : default;

        private static void BeginNotification(CommandStatus __1, out TimingSpan __state) =>
            __state = removeDepth > 0 ? Start("RaiseEvents." + __1) : default;

        private static void BeginUpdate(MethodBase __originalMethod, out TimingSpan __state) =>
            __state = profileDepth > 0 ? Start(__originalMethod.Name) : default;

        private static void BeginStash(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("trade_grid", "PlayerStash") ?? default;

        private static void BeginStock(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("trade_grid", "TraderStock") ?? default;

        private static void End(TimingSpan __state, Exception __exception) =>
            __state.End(__exception == null ? "ok" : "exception");
    }
}
