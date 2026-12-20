using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using EFT.UI.Ragfair;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SPT.Common.Http;

namespace ModernTarkov
{
    internal static class FleaFees
    {
        // SPT reports tax synchronously inside the UI prefix, before EFT queues the operation.
        // Never carry a quote past this invocation (cancel, confirmation dialog, error or nested sale).
        [ThreadStatic] private static Dictionary<string, JObject> quotes;

        internal static void Install(ManualLogSource logger)
        {
            var harmony = new Harmony(Plugin.PluginId + ".listing-fees");
            try
            {
                var put = AccessTools.DeclaredMethod(typeof(RequestHandler), "PutJson", new[] { typeof(string), typeof(string) });
                var send = AccessTools.DeclaredMethod(typeof(ProfileEndpointFactoryAbstractClass), "SendOperationRightNow",
                    new[] { typeof(object), typeof(Comfort.Common.Callback) });
                if (put?.ReturnType != typeof(string) || !put.IsStatic || send?.ReturnType != typeof(void) || send.IsStatic)
                    throw new MissingMethodException("Unexpected SPT PutJson or EFT SendOperationRightNow signature.");
                harmony.Patch(send, prefix: new HarmonyMethod(typeof(FleaFees), nameof(Attach)));
                harmony.Patch(put, prefix: new HarmonyMethod(typeof(FleaFees), nameof(Capture)));
                Watch(harmony, AccessTools.DeclaredMethod(typeof(AddOfferWindow), "method_5", Type.EmptyTypes));
                ClientVersionPatch.Register(Feature.ListingFees);
                logger.LogInfo("Combined listing fee hooks ready, pending server support.");
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                logger.LogWarning($"Skipping combined listing fees: {error.Message}");
                return;
            }
            Compatibility.FastSellInFlea.Install(logger);
        }

        internal static void Watch(Harmony harmony, MethodInfo method)
        {
            if (method?.ReturnType != typeof(void) || method.ContainsGenericParameters ||
                (method.DeclaringType == typeof(AddOfferWindow) && method.IsStatic))
                throw new MissingMethodException("Unexpected flea listing method.");
            harmony.Patch(method,
                prefix: new HarmonyMethod(typeof(FleaFees), nameof(Begin)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(FleaFees), nameof(End)));
        }

        private static void Begin(out Dictionary<string, JObject> __state)
        {
            __state = quotes;
            quotes = ClientVersionPatch.IsEnabled(Feature.ListingFees) ? new Dictionary<string, JObject>(StringComparer.Ordinal) : null;
        }

        private static void End(Dictionary<string, JObject> __state) => quotes = __state;

        private static bool Capture(string __0, string __1, ref string __result)
        {
            if (quotes == null || __0 != VersionProtocol.FeePath || string.IsNullOrEmpty(__1))
                return true;
            JObject quote;
            try { quote = JObject.Parse(__1); }
            catch (JsonException) { return true; }
            if (quote["id"]?.Type != JTokenType.String || quote["tpl"]?.Type != JTokenType.String ||
                quote["count"]?.Type != JTokenType.Integer || quote["fee"]?.Type != JTokenType.Integer ||
                !int.TryParse(quote["count"].ToString(), out var count) || count <= 0 ||
                !int.TryParse(quote["fee"].ToString(), out var fee) || fee < 0)
                return true;

            quote["version"] = VersionProtocol.Current;
            quotes[(string)quote["id"]] = quote;
            Plugin.ReportMarket("fee_captured");
            __result = string.Empty; // Both supported callers discard the response.
            return false;
        }

        private static void Attach(ProfileEndpointFactoryAbstractClass __instance, ref object __0)
        {
            if (quotes == null || quotes.Count == 0 ||
                !(__0 is Class47<string, bool, string[], GClass2335[]> offer) ||
                offer.Action != "RagFairAddOffer" || offer.items == null || offer.items.Length == 0 ||
                !Uri.TryCreate(__instance.Gclass1392_0?.Main, UriKind.Absolute, out var server) ||
                !ClientVersionPatch.IsEnabled(Feature.ListingFees, server))
                return;

            // SPT charges once per offer and looks up the first item even for stacks and packs.
            if (!quotes.TryGetValue(offer.items[0], out var quote))
                return;
            __0 = new Dictionary<string, object>
            {
                ["Action"] = offer.Action, ["sellInOnePiece"] = offer.sellInOnePiece,
                ["items"] = offer.items, ["requirements"] = offer.requirements,
                [VersionProtocol.FeeField] = quote
            };
            quotes.Clear();
            Plugin.ReportMarket("fee_combined");
        }
    }
}
