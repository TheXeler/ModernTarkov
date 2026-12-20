using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using EFT.InventoryLogic;
using EFT.Quests;
using EFT.UI;
using HarmonyLib;

namespace ModernTarkovProbe
{
    internal static class QuestTiming
    {
        [Flags]
        private enum QuestActions { QuestAccept = 1, QuestHandover = 2, QuestComplete = 4 }

        [ThreadStatic] private static long? batchId;
        [ThreadStatic] private static int queueDepth;
        [ThreadStatic] private static bool preparingHandover;
        private static long nextBatchId;

        internal static long? CurrentBatchId => batchId;

        internal static bool InstallQueue(Harmony harmony)
        {
            var endpoint = typeof(ProfileEndpointFactoryAbstractClass);
            var reply = AccessTools.DeclaredMethod(endpoint, "method_17");
            var parameters = reply?.GetParameters();
            if (parameters?.Length != 2 || parameters[0].ParameterType != typeof(object[]))
                throw new MissingMethodException(endpoint.FullName, "method_17(object[], ...)");
            harmony.Patch(reply, Hook(nameof(BeginBatch)), finalizer: Hook(nameof(EndBatch)));

            foreach (var name in new[] { "method_18", "method_15", "method_12", "TrySendCommands" })
                PatchStage(harmony, endpoint, name, nameof(BeginQueueStage));
            return true;
        }

        internal static bool InstallUi(Harmony harmony)
        {
            PatchUiAction(harmony, typeof(QuestView), "StartQuest");
            PatchUiAction(harmony, typeof(QuestView), "FinishQuest");
            PatchUiAction(harmony, typeof(QuestObjectiveView), "method_2");

            PatchStage(harmony, typeof(HandoverQuestItemsWindow), "Show", nameof(BeginUiStage));
            PatchStage(harmony, typeof(HandoverQuestItemsWindow), "Accept", nameof(BeginUiStage));
            PatchStage(harmony, typeof(QuestView), "UpdateView", nameof(BeginBatchUiStage));
            PatchStage(harmony, typeof(QuestView), "ShowQuestMessage", nameof(BeginBatchUiStage));
            PatchStage(harmony, typeof(LocalQuestControllerClass), "SetConditionalStatus", nameof(BeginBatchUiStage));
            PatchStage(harmony, typeof(ConditionProgressChecker), "CallConditionChanged", nameof(BeginBatchUiStage));
            PatchStage(harmony, typeof(QuestObjectiveView), "OnConditionChanged", nameof(BeginBatchUiStage));
            return true;
        }

        internal static bool InstallInventory(Harmony harmony)
        {
            PatchStage(harmony, typeof(GClass3999<QuestClass>), "GetItemsForCondition", nameof(BeginInventoryScan),
                typeof(Inventory), typeof(ConditionItem));
            PatchStage(harmony, typeof(Inventory), "GetWeaponAssembly", nameof(BeginInventoryScan),
                typeof(IEnumerable<Item>), typeof(ConditionWeaponAssembly), typeof(bool));
            return true;
        }

        internal static bool InstallController(Harmony harmony)
        {
            PatchControllerStep(harmony, nameof(LocalQuestControllerClass.AcceptQuest), nameof(BeginAcceptStep));
            PatchControllerStep(harmony, nameof(LocalQuestControllerClass.HandoverItem), nameof(BeginHandoverStep));
            PatchControllerStep(harmony, nameof(LocalQuestControllerClass.FinishQuest), nameof(BeginFinishStep));
            return true;
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(QuestTiming), name);

        private static void PatchStage(Harmony harmony, Type type, string name, string prefix, params Type[] arguments)
        {
            var method = AccessTools.DeclaredMethod(type, name, arguments.Length == 0 ? null : arguments) ??
                         throw new MissingMethodException(type.FullName, name);
            harmony.Patch(method, Hook(prefix), finalizer: Hook(nameof(EndStage)));
        }

        private static void PatchUiAction(Harmony harmony, Type type, string name)
        {
            var method = AccessTools.DeclaredMethod(type, name, new[] { typeof(QuestClass) });
            if (method?.ReturnType != typeof(Task))
                throw new MissingMethodException(type.FullName, name + "(QuestClass)");
            harmony.Patch(method, Hook(nameof(BeginUiAction)), Hook(nameof(ObserveUiAction)),
                finalizer: Hook(nameof(RestoreUiAction)));
        }

        private static void PatchControllerStep(Harmony harmony, string name, string prefix)
        {
            var controller = typeof(LocalQuestControllerClass);
            var method = AccessTools.DeclaredMethod(controller, name);
            var stateMachine = method?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType ??
                               throw new MissingMethodException(controller.FullName, name);
            PatchStage(harmony, stateMachine, "MoveNext", prefix, Type.EmptyTypes);
        }

        [HarmonyPriority(Priority.First)]
        private static void BeginBatch(object[] __0, out (bool Entered, long? Previous, TimingSpan Span) __state)
        {
            __state = (true, batchId, default);
            queueDepth++;
            batchId = null;
            var timing = Plugin.Report?.Timing;
            if (timing == null || __0 == null)
                return;

            QuestActions actions = 0;
            foreach (var command in __0)
                actions |= GetQuestAction(command);
            if (actions == 0)
                return;

            batchId = Interlocked.Increment(ref nextBatchId);
            __state.Span = timing.Begin("quest_queue_callback", actions.ToString().Replace(", ", "+"));
        }

        // EFT also uses these command types for repeatable quest rerolls, failures and achievements.
        private static QuestActions GetQuestAction(object command) => command switch
        {
            Class60<string, string> { Gparam_0: "QuestAccept" } => QuestActions.QuestAccept,
            Class61<string, string, string> { Gparam_0: "QuestAccept" } => QuestActions.QuestAccept,
            Class64<string, string, string, GClass1433[]> { Gparam_0: "QuestHandover" } => QuestActions.QuestHandover,
            Class63<string, string, bool> { Gparam_0: "QuestComplete" } => QuestActions.QuestComplete,
            Class62<string, string, bool, string> { Gparam_0: "QuestComplete" } => QuestActions.QuestComplete,
            _ => 0
        };

        private static void EndBatch((bool Entered, long? Previous, TimingSpan Span) __state, Exception __exception)
        {
            if (!__state.Entered)
                return;

            queueDepth--;
            batchId = __state.Previous;
            EndStage(__state.Span, __exception);
        }

        private static void BeginQueueStage(MethodBase __originalMethod, out TimingSpan __state) =>
            __state = queueDepth > 0
                ? Plugin.Report?.Timing?.Begin(batchId.HasValue ? "quest_queue_stage" : "inventory_queue_stage", __originalMethod.Name) ?? default
                : default;

        private static void BeginUiAction(MethodBase __originalMethod, out (bool Previous, TimingSpan Setup, TimingSpan Total) __state)
        {
            __state = (preparingHandover, default, default);
            var isHandover = __originalMethod.DeclaringType == typeof(QuestObjectiveView);
            preparingHandover |= isHandover;
            var timing = Plugin.Report?.Timing;
            if (timing == null)
                return;

            var subject = isHandover ? "HandoverItem" : __originalMethod.Name;
            __state.Setup = timing.Begin("quest_ui_setup", subject);
            __state.Total = timing.Begin("quest_ui_action", subject);
        }

        private static void ObserveUiAction(Task __result, (bool Previous, TimingSpan Setup, TimingSpan Total) __state)
        {
            __state.Setup.End("ok");
            CallbackTiming.ObserveTask(__result, __state.Total);
        }

        private static void RestoreUiAction((bool Previous, TimingSpan Setup, TimingSpan Total) __state, Exception __exception)
        {
            preparingHandover = __state.Previous;
            if (__exception == null)
                return;

            __state.Setup.End("exception");
            __state.Total.End("exception");
        }

        private static void BeginUiStage(MethodBase __originalMethod, out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("quest_ui_stage", __originalMethod.DeclaringType.Name + "." + __originalMethod.Name) ?? default;

        private static void BeginBatchUiStage(MethodBase __originalMethod, out TimingSpan __state)
        {
            __state = default;
            if (batchId.HasValue)
                BeginUiStage(__originalMethod, out __state);
        }

        private static void BeginInventoryScan(MethodBase __originalMethod, out TimingSpan __state) =>
            __state = batchId.HasValue || preparingHandover
                ? Plugin.Report?.Timing?.Begin("quest_inventory_scan", __originalMethod.Name) ?? default : default;

        private static void BeginAcceptStep(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("quest_controller_step", nameof(LocalQuestControllerClass.AcceptQuest)) ?? default;

        private static void BeginHandoverStep(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("quest_controller_step", nameof(LocalQuestControllerClass.HandoverItem)) ?? default;

        private static void BeginFinishStep(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("quest_controller_step", nameof(LocalQuestControllerClass.FinishQuest)) ?? default;

        private static void EndStage(TimingSpan __state, Exception __exception) =>
            __state.End(__exception == null ? "ok" : "exception");
    }
}
