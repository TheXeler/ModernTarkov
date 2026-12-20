using System;
using System.Collections.Generic;
using HarmonyLib;

namespace ModernTarkov
{
    public sealed partial class Plugin
    {
        [HarmonyPatch(typeof(DataHandlerClass), "method_3", typeof(Class312))]
        private static class MoveReceiptPatch
        {
            private static void Postfix(Class312 __0, Dictionary<string, string> __result)
            {
                if (__result != null && Uri.TryCreate(__0.CurSelectedURLFull, UriKind.Absolute, out var url) &&
                    url.AbsolutePath.EndsWith(TradeRepairProtocol.Path, StringComparison.Ordinal))
                    ClientVersionPatch.TryAddHeader(Feature.Receipts, url, __result, TradeRepairProtocol.ReceiptHeader, "2");
            }
        }
    }
}
