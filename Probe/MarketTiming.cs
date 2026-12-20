using System;
using System.Reflection;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using HarmonyLib;

namespace ModernTarkovProbe
{
    internal static class MarketTiming
    {
        private static EventInfo diagnostic;
        private static readonly Action<string> Record = subject =>
        {
            var span = Plugin.Report?.Timing?.Begin("market_decision", subject) ?? default;
            span.End("ok");
        };

        internal static bool Subscribe(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue("xeler.moderntarkov", out var plugin))
                return false;
            var evt = plugin.Instance.GetType().GetEvent("MarketDiagnostic", BindingFlags.Static | BindingFlags.Public);
            if (evt?.EventHandlerType != typeof(Action<string>))
                return false;
            evt.AddEventHandler(null, Record);
            diagnostic = evt;
            return true;
        }

        internal static void Unsubscribe()
        {
            diagnostic?.RemoveEventHandler(null, Record);
            diagnostic = null;
        }

        internal static bool InstallListing(Harmony harmony)
        {
            Watch(harmony, typeof(EFT.UI.Ragfair.AddOfferWindow), "method_5");
            Watch(harmony, typeof(EFT.UI.Ragfair.AddOfferWindow), "Close");
            Watch(harmony, typeof(RagFairClass), "AddOffer", "Boolean", "String[]", "GClass2335[]", "Action");
            Watch(harmony, typeof(Class308), "RagfairAddOffer", "Boolean", "String[]", "GClass2335[]", "Callback");
            return true;
        }

        internal static bool InstallQuickListing(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue("katrin0522.FastSellInFlea", out var plugin))
                return false;
            var type = plugin.Instance.GetType().Assembly.GetType("FastSellInFlea.Utils.FleaUtils", true);
            Watch(harmony, type, "TryAddOfferToFlea", "IEnumerable`1", "Double");
            Watch(harmony, type, "TryAddOfferToFlea", "Item", "Double", "Action`1");
            return true;
        }

        internal static bool InstallSync(Harmony harmony)
        {
            var handler = AccessTools.TypeByName("SPT.Common.Http.RequestHandler");
            foreach (var name in new[] { "GetJson", "PutJson", "PostJson" })
            {
                var method = AccessTools.DeclaredMethod(handler, name, name == "GetJson"
                    ? new[] { typeof(string) } : new[] { typeof(string), typeof(string) });
                if (method?.ReturnType != typeof(string) || !method.IsStatic)
                    throw new MissingMethodException(handler.FullName, name);
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(MarketTiming), nameof(BeginSync)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(MarketTiming), nameof(End)) { priority = Priority.Last });
            }
            return true;
        }

        private static void BeginSync(MethodBase __originalMethod, string __0, out TimingSpan __state)
        {
            __state = default;
            try
            {
                var route = HttpTraffic.Classify((__0 ?? "").Split('?', '#')[0]);
                // For unclassified plugin routes identify the caller without writing URLs or payloads.
                if (route == "other")
                {
                    foreach (var frame in new StackTrace(false).GetFrames() ?? Array.Empty<StackFrame>())
                    {
                        var type = frame.GetMethod()?.DeclaringType;
                        if (type == null || type == typeof(MarketTiming) || type == __originalMethod.DeclaringType ||
                            type.Assembly.IsDynamic || type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true)
                            continue;
                        route = "other/" + type.Assembly.GetName().Name.Replace(',', '_');
                        break;
                    }
                }
                __state = Plugin.Report?.Timing?.Begin("sync_json", __originalMethod.Name + " " + route) ?? default;
            }
            catch (Exception error) { Plugin.Warn(error); }
        }

        internal static bool InstallRequests(Harmony harmony)
        {
            WatchTask(harmony, typeof(RagFairClass), "GetOffers", typeof(bool), typeof(EFT.UI.Ragfair.FilterRule));
            WatchTask(harmony, typeof(RagFairClass), "Purchase", typeof(CustomizationClass));
            WatchTask(harmony, typeof(EFT.UI.Ragfair.OfferViewList), "method_12", typeof(bool), typeof(Action));
            var apply = AccessTools.DeclaredMethod(typeof(RagFairClass), "method_5",
                new[] {typeof(EFT.UI.Ragfair.OffersList), typeof(System.Collections.Generic.Dictionary<string, int>),
                    typeof(bool), typeof(bool)});
            if (apply?.ReturnType != typeof(ValueTuple<int, string>) || apply.IsStatic)
                throw new MissingMethodException("RagFairClass.method_5");
            harmony.Patch(apply, prefix: new HarmonyMethod(typeof(MarketTiming), nameof(BeginApply)),
                finalizer: new HarmonyMethod(typeof(MarketTiming), nameof(End)));
            return true;
        }

        private static void BeginApply(out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("market_ui", "RagFairClass.ApplyOffers") ?? default;

        private static void WatchTask(Harmony harmony, Type type, string name, params Type[] signature)
        {
            var method = AccessTools.DeclaredMethod(type, name, signature);
            if (method == null || method.IsStatic || !typeof(Task).IsAssignableFrom(method.ReturnType))
                throw new MissingMethodException(type.FullName, name);
            var prefix = name == "GetOffers" ? nameof(BeginSearch) : nameof(BeginTask);
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(MarketTiming), prefix),
                finalizer: new HarmonyMethod(typeof(MarketTiming), nameof(EndTask)));
        }

        private static void BeginSearch(bool __0, EFT.UI.Ragfair.FilterRule __1, out TimingSpan __state)
        {
            var kind = !string.IsNullOrEmpty(__1.LinkedSearchId) ? "linked" :
                !string.IsNullOrEmpty(__1.NeededSearchId) ? "needed" :
                !string.IsNullOrEmpty(__1.FilterSearchId) ? "filter" :
                __1.BuildItems?.Count > 0 ? "build" : "browse";
            __state = Plugin.Report?.Timing?.Begin("market_task", "GetOffers." + kind +
                (__0 ? ".categories" : ".page")) ?? default;
        }

        private static void BeginTask(MethodBase __originalMethod, out TimingSpan __state) =>
            __state = Plugin.Report?.Timing?.Begin("market_task", __originalMethod.DeclaringType.Name + "." +
                __originalMethod.Name) ?? default;

        private static void EndTask(Task __result, TimingSpan __state, Exception __exception)
        {
            if (!__state.IsActive) return;
            if (__exception != null || __result == null)
            {
                __state.End(__exception == null ? "no_task" : "exception");
                return;
            }
            _ = __result.ContinueWith(task => __state.End(task.Status.ToString()), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        [ThreadStatic] private static int closing;

        internal static bool InstallCleanup(Harmony harmony)
        {
            var close = AccessTools.DeclaredMethod(typeof(EFT.UI.Ragfair.AddOfferWindow), "Close", Type.EmptyTypes);
            if (close?.ReturnType != typeof(void) || close.IsStatic)
                throw new MissingMethodException("AddOfferWindow.Close");
            harmony.Patch(close, prefix: new HarmonyMethod(typeof(MarketTiming), nameof(EnterClose)),
                finalizer: new HarmonyMethod(typeof(MarketTiming), nameof(LeaveClose)));
            foreach (var pair in new[]
            {
                (typeof(EFT.UI.DragAndDrop.GridView), "Close"),
                (typeof(RagfairOfferSellHelperClass), "ClearSelectedList"),
                (typeof(RagfairOfferSellHelperClass), "Dispose"),
                (typeof(EFT.UI.WeaponModding.WeaponPreview), "Hide")
            })
            {
                var method = AccessTools.DeclaredMethod(pair.Item1, pair.Item2, Type.EmptyTypes);
                if (method?.ReturnType != typeof(void) || method.IsStatic)
                    throw new MissingMethodException(pair.Item1.FullName, pair.Item2);
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(MarketTiming), nameof(BeginCleanup)),
                    finalizer: new HarmonyMethod(typeof(MarketTiming), nameof(End)));
            }
            return true;
        }

        private static void EnterClose() => closing++;
        private static void LeaveClose() => closing--;
        private static void BeginCleanup(MethodBase __originalMethod, out TimingSpan __state) =>
            __state = closing > 0 ? Plugin.Report?.Timing?.Begin("market_cleanup",
                __originalMethod.DeclaringType.Name + "." + __originalMethod.Name) ?? default : default;

        internal static bool InstallMarket(Harmony harmony)
        {
            var screen = typeof(EFT.UI.Ragfair.RagfairScreen);
            var list = typeof(EFT.UI.Ragfair.OfferViewList);
            Watch(harmony, screen, "Show", "Profile", "InventoryController", "CompoundItem[]",
                "IHealthController", "ISession", "GClass3943");
            Watch(harmony, screen, "Close");
            Watch(harmony, list, "Show", "EViewListType", "HandbookClass", "String", "GClass1632",
                "Dictionary`2", "ItemUiContext", "RagFairClass", "InventoryController", "InsuranceCompanyClass",
                "SocialNetworkClass", "Action`2", "Action`2", "Action`2", "Action`1", "Action`1", "GClass3943");
            Watch(harmony, list, "Close");
            Watch(harmony, list, "UpdateOffersForced");
            // Build 40087: category/page updates and binding an individual list element.
            Watch(harmony, list, "method_14", "GStruct451");
            Watch(harmony, list, "method_17", "GClass3944", "UIElement");
            return true;
        }

        internal static bool InstallReturn(Harmony harmony)
        {
            var inventory = typeof(EFT.UI.InventoryScreen);
            Watch(harmony, inventory, "Show", "GClass3871");
            Watch(harmony, inventory.GetNestedType("GClass3871", BindingFlags.Public | BindingFlags.NonPublic),
                "ShowAction", "InventoryScreen");
            Watch(harmony, typeof(EFT.UI.MenuScreen), "method_9", "Boolean");
            return true;
        }

        internal static bool InstallPresence(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue("com.fika.core", out var plugin))
                return false;
            var assembly = plugin.Instance.GetType().Assembly;
            Watch(harmony, assembly.GetType("Fika.Core.UI.Custom.MainMenuUIScript", true),
                "UpdatePresence", "EFikaPlayerPresence");
            Watch(harmony, assembly.GetType("Fika.Core.Networking.Http.FikaRequestHandler", true),
                "SetPresence", "FikaSetPresence");
            return true;
        }

        private static void Watch(Harmony harmony, Type type, string name, params string[] parameters)
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly |
                (name == "SetPresence" || name == "TryAddOfferToFlea" ? BindingFlags.Static : BindingFlags.Instance);
            foreach (var method in type.GetMethods(flags))
            {
                if (method.Name != name || method.ReturnType != typeof(void))
                    continue;
                var names = Array.ConvertAll(method.GetParameters(), p => p.ParameterType.Name);
                if (string.Join(",", names) != string.Join(",", parameters))
                    continue;
                harmony.Patch(method,
                    prefix: new HarmonyMethod(typeof(MarketTiming), nameof(Begin)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(MarketTiming), nameof(End)) { priority = Priority.Last });
                return;
            }
            throw new MissingMethodException(type.FullName, name);
        }

        private static void Begin(MethodBase __originalMethod, out TimingSpan __state)
        {
            var name = __originalMethod.Name;
            var kind = name == "UpdatePresence" || name == "SetPresence" ? "fika_presence" : "market_ui";
            if (name == "TryAddOfferToFlea")
                name += __originalMethod.GetParameters().Length == 2 ? ".batch" : ".single";
            __state = Plugin.Report?.Timing?.Begin(kind, __originalMethod.DeclaringType.Name + "." + name) ?? default;
        }

        private static void End(TimingSpan __state, Exception __exception) =>
            __state.End(__exception == null ? "ok" : "exception");
    }
}
