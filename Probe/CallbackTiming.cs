using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using EFT;
using EFT.InputSystem;
using EFT.UI;
using HarmonyLib;

namespace ModernTarkovProbe
{
    internal static class CallbackTiming
    {
        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(CallbackTiming), name);

        internal static bool Install(Harmony harmony)
        {
            var end = Hook(nameof(EndCallback));
            var queue = AccessTools.DeclaredMethod(typeof(ProfileEndpointFactoryAbstractClass), "method_17");
            if (queue?.ReturnType != typeof(void) || queue.IsStatic || queue.GetParameters().Length != 2 ||
                queue.GetParameters()[0].ParameterType != typeof(object[]))
                throw new MissingMethodException("Unexpected inventory callback signature");
            harmony.Patch(queue, Hook(nameof(BeginProfileCallback)), finalizer: end);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GClass2331), "UpdateProfile"),
                Hook(nameof(BeginProfileUpdate)), finalizer: end);
            InstallProfileUpdateStages(harmony);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(QuestsListView), "UpdateVisibility"),
                Hook(nameof(BeginQuestListRefresh)), finalizer: end);
            return true;
        }

        private static void InstallProfileUpdateStages(Harmony harmony)
        {
            var controller = typeof(GClass2331);
            var methodNames = new[]
            {
                "method_0", "method_1", "method_2", "method_3", "method_4", "method_5",
                "method_6", "method_7", "method_8", "method_9", "method_10", "method_11"
            };
            foreach (var name in methodNames)
            {
                MethodInfo method = null;
                foreach (var candidate in AccessTools.GetDeclaredMethods(controller))
                {
                    if (candidate.Name != name) continue;
                    method = candidate;
                    break;
                }
                if (method == null || method.IsStatic || method.ReturnType != typeof(void))
                    throw new MissingMethodException(controller.FullName, name);
                harmony.Patch(method, Hook(nameof(BeginProfileUpdateStage)), finalizer: Hook(nameof(EndProfileUpdateStage)));
            }
        }

        internal static bool InstallQuestActions(Harmony harmony)
        {
            var start = Hook(nameof(BeginQuestAction));
            var observe = Hook(nameof(ObserveTask));
            var error = Hook(nameof(QuestActionException));
            foreach (var name in new[] { "QuestAccept", "QuestHandover", "QuestComplete" })
                harmony.Patch(AccessTools.DeclaredMethod(typeof(Class308), name), start, observe, finalizer: error);
            return true;
        }

        internal static bool InstallRaidMenu(Harmony harmony)
        {
            var end = Hook(nameof(EndCallback));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(EftGamePlayerOwner), "TranslateExitScreenInput"),
                Hook(nameof(BeginRaidEscape)), finalizer: end);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(MenuScreen), "Show",
                    new[] { typeof(Profile), typeof(MatchmakerPlayerControllerClass), typeof(ESessionMode) }),
                Hook(nameof(BeginMenuShow)), finalizer: end);
            harmony.Patch(AccessTools.DeclaredMethod(AccessTools.Inner(typeof(MenuScreen), "Class2948"), "method_0"),
                Hook(nameof(BeginMenuCleanup)), finalizer: end);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(MemoryControllerClass), "Collect",
                    new[] { typeof(int), typeof(GCCollectionMode), typeof(bool), typeof(bool), typeof(bool) }),
                Hook(nameof(BeginMemoryCollection)), finalizer: end);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(MemoryControllerClass), "EmptyWorkingSet", Type.EmptyTypes),
                Hook(nameof(BeginWorkingSetTrim)), finalizer: end);
            return true;
        }

        private static void BeginRaidEscape(ECommand __0, out TimingSpan __state) =>
            __state = __0 == ECommand.Escape
                ? Plugin.Report?.Timing?.Begin("raid_escape", "TranslateExitScreenInput") ?? default
                : default;

        private static void BeginMenuShow(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("menu_show", "MenuScreen.Show") ?? default;

        private static void BeginMenuCleanup(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("menu_cleanup", "MenuScreen") ?? default;

        private static void BeginMemoryCollection(bool __4, out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("memory_collect", __4 ? "forced" : "normal") ?? default;

        private static void BeginWorkingSetTrim(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("empty_working_set", "Windows") ?? default;

        private static void BeginProfileCallback(object[] __0, out TimingSpan __state)
        {
            var first = __0 != null && __0.Length > 0 ? __0[0]?.GetType().Name : null;
            __state = Plugin.Report?.Timing?.Begin("profile_callback",
                $"inventory_queue commands={__0?.Length ?? 0} first={first ?? "none"}") ?? default;
            // Only record a command type and count. Never serialize command payloads.
            if (__0 == null || !__state.IsActive) return;
            try
            {
                foreach (var command in __0)
                {
                    var type = command?.GetType();
                    if (type == null || !type.IsGenericType || type.GetGenericTypeDefinition().FullName != "Class10`5" ||
                        type.Assembly != typeof(ProfileEndpointFactoryAbstractClass).Assembly) continue;
                    if (type.GetProperty("Action")?.GetValue(command) as string != "TradingConfirm" ||
                        type.GetProperty("type")?.GetValue(command) as string != "sell_to_trader") continue;
                    var span = Plugin.Report?.Timing?.Begin("trade_stage", "SaleResponse") ?? default;
                    span.End("commands=" + __0.Length);
                    break;
                }
            }
            catch (Exception error) { Plugin.Warn(error); }
        }

        private static void BeginProfileUpdate(ProfileChangesPocoClass __0, out TimingSpan __state)
        {
            var subject = "UpdateProfile";
            if (__0 != null)
            {
                subject += " traders=" + Count(__0.TradersData) + " quests=" + Count(__0.QuestsStatus) +
                           " new_quests=" + Count(__0.Quests) + " daily=" + Count(__0.RepeatableQuests) +
                           " stash=" + (__0.Stash == null ? 0 : 1) +
                           " area_stashes=" + Count(__0.HideoutAreaStashes);
            }
            __state = Plugin.Report?.Timing?.Begin("profile_update", subject) ?? default;
        }

        private static void BeginProfileUpdateStage(MethodBase __originalMethod, object[] __args,
            out TimingSpan __state)
        {
            var subject = ProfileStageName(__originalMethod.Name);
            if (__originalMethod.Name == "method_8" && __args.Length > 1)
            {
                var stashes = __args[1] as System.Collections.IDictionary;
                subject += " areas=" + (stashes?.Count ?? 0);
            }
            else if (__originalMethod.Name == "method_9" && __args.Length > 0)
            {
                var items = __args[0] as Array;
                subject += " flat=" + (items?.Length ?? 0);
            }
            else if ((__originalMethod.Name == "method_10" || __originalMethod.Name == "method_11") &&
                     __args.Length > 1)
            {
                var items = __args[1] as Array;
                subject += " flat=" + (items?.Length ?? 0);
            }
            __state = Plugin.Report?.Timing?.Begin("profile_update_stage", subject) ?? default;
        }

        private static string ProfileStageName(string methodName)
        {
            switch (methodName)
            {
                case "method_0": return "transfer_limits";
                case "method_1": return "unlocked_recipes";
                case "method_2": return "quest_status";
                case "method_3": return "trader_data";
                case "method_4": return "skills";
                case "method_5": return "experience";
                case "method_6": return "quest_templates";
                case "method_7": return "daily_quests";
                case "method_8": return "stash_changes";
                case "method_9": return "add_items";
                case "method_10": return "remove_items_and_pin_state";
                case "method_11": return "refresh_changed_items";
                default: return methodName;
            }
        }

        private static int Count(Array values) => values?.Length ?? 0;

        private static int Count(System.Collections.IDictionary values) => values?.Count ?? 0;

        private static void EndProfileUpdateStage(TimingSpan __state, Exception __exception) =>
            __state.End(__exception == null ? "ok" : "exception");

        private static void BeginQuestListRefresh(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("quest_list_refresh", "UpdateVisibility") ?? default;

        private static void EndCallback(TimingSpan __state, Exception __exception)
        {
            __state.End(__exception == null ? "ok" : "exception");
            if (__exception == null || !__state.IsActive) return;
            try
            {
                var root = __exception.GetBaseException();
                var summary = new System.Text.StringBuilder(root.GetType().Name);
                var trace = new System.Diagnostics.StackTrace(root, false);
                for (int i = 0; i < Math.Min(6, trace.FrameCount); ++i)
                {
                    var method = trace.GetFrame(i)?.GetMethod();
                    if (method != null) summary.Append(' ').Append(method.DeclaringType?.Name).Append('.').Append(method.Name);
                }
                var span = Plugin.Report?.Timing?.Begin("callback_error", "managed_stack") ?? default;
                span.End(summary.ToString().Replace(',', '_').Replace('\r', ' ').Replace('\n', ' '));
            }
            catch (Exception error) { Plugin.Warn(error); }
        }

        private static void BeginQuestAction(MethodBase __originalMethod, out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("quest_ack", __originalMethod.Name) ?? default;

        internal static void ObserveTask(Task __result, TimingSpan __state)
        {
            if (!__state.IsActive)
                return;
            if (__result == null)
            {
                __state.End("no_task");
                return;
            }
            _ = __result.ContinueWith(task => __state.End(task.Status.ToString(),
                    completedBatchId: QuestTiming.CurrentBatchId), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private static void QuestActionException(TimingSpan __state, Exception __exception)
        {
            if (__exception != null)
                __state.End("exception");
        }
    }
}
