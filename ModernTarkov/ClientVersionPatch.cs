using System;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;

namespace ModernTarkov
{
    [HarmonyPatch(typeof(DataHandlerClass), "method_3", typeof(Class312))]
    internal static class ClientVersionPatch
    {
        private static Negotiation current;
        private static Feature installed;

        // Registration happens during plugin startup, after each patch group succeeds.
        internal static void Register(Feature features) => installed |= features;

        private static void Postfix(Class312 __0, Dictionary<string, string> __result)
        {
            if (__result == null || !Uri.TryCreate(__0.CurSelectedURLFull, UriKind.Absolute, out var url))
                return;
            if (url.AbsolutePath.EndsWith(TradeRepairProtocol.Path, StringComparison.Ordinal))
                MarketPrices.Invalidate();
            if (!url.AbsolutePath.EndsWith(VersionProtocol.StartPath, StringComparison.Ordinal))
                return;

            MarketPrices.Invalidate();
            Volatile.Write(ref current, null);
            Plugin.CheckBundleDigest(null);
            var offered = installed;
            if ((offered & Feature.BundleDigest) != 0 && Plugin.BundleDigest is string digest)
                __result[BundleIndex.Header] = digest;
            else
                offered &= ~Feature.BundleDigest;
            offered = NetworkFeatures.Normalize(offered);
            Volatile.Write(ref current, new Negotiation(__0, ServerKey(url), GClass651.PhpSessionId, offered));
            __result[VersionProtocol.Header] = VersionProtocol.Current;
            __result[NetworkFeatures.RequestHeader] = NetworkFeatures.Encode(offered);
        }

        [HarmonyPatch(typeof(DataHandlerClass), "method_5", typeof(Class312), typeof(GClass650))]
        internal static class ResponsePatch
        {
            private static void Postfix(Class312 __0, GClass650 __1)
            {
                if (__0.CurSelectedURLFull?.EndsWith(TradeRepairProtocol.Path, StringComparison.Ordinal) == true)
                    MarketPrices.Invalidate();
                var negotiation = Volatile.Read(ref current);
                if (negotiation == null || !ReferenceEquals(negotiation.Request, __0) ||
                    negotiation.Session != GClass651.PhpSessionId ||
                    !Uri.TryCreate(__0.CurSelectedURLFull, UriKind.Absolute, out var url) ||
                    negotiation.Server != ServerKey(url))
                    return;

                var accepted = ReadHeader(__1, VersionProtocol.AcceptedHeader);
                var advertised = ReadHeader(__1, VersionProtocol.ServerVersionHeader);
                var serverVersion = VersionProtocol.ParseVersion(advertised) ?? VersionProtocol.ParseVersion(accepted);
                var enabled = Feature.None;
                if (__1.responseCode == 200 && VersionProtocol.IsCompatible(accepted) &&
                    (advertised == null || advertised == accepted))
                    NetworkFeatures.TrySelect(ReadHeader(__1, NetworkFeatures.ResponseHeader), negotiation.Offered, out enabled);
                negotiation.Enabled = enabled;
                if (!ReferenceEquals(Volatile.Read(ref current), negotiation))
                    return;
                Plugin.CheckBundleDigest((enabled & Feature.BundleDigest) != 0 ? ReadHeader(__1, BundleIndex.Header) : null);
                Plugin.LogProtocol(serverVersion, enabled);
            }

            private static string ReadHeader(GClass650 response, string name)
            {
                string value = null;
                if (response.responseHeaders != null)
                    foreach (var header in response.responseHeaders)
                        if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
                        {
                            if (value != null) return string.Empty;
                            value = header.Value;
                        }
                return value;
            }
        }

        internal static object ConnectionFor(Feature feature, Uri url = null)
        {
            var active = Volatile.Read(ref current);
            return active != null && (active.Enabled & feature) == feature && active.Session == GClass651.PhpSessionId &&
                   (url == null || active.Server == ServerKey(url)) ? active : null;
        }

        internal static bool IsEnabled(Feature feature, Uri url = null) => ConnectionFor(feature, url) != null;

        internal static bool TryAddHeader(Feature feature, Uri url, Dictionary<string, string> headers, string name, string value)
        {
            if (!IsEnabled(feature, url))
                return false;

            headers[VersionProtocol.Header] = VersionProtocol.Current;
            headers[name] = value;
            return true;
        }

        private static string ServerKey(Uri url)
        {
            var path = url.AbsolutePath;
            var route = path.LastIndexOf("/client/", StringComparison.Ordinal);
            return url.GetLeftPart(UriPartial.Authority) + (route < 0 ? path.TrimEnd('/') : path.Substring(0, route));
        }

        private sealed class Negotiation
        {
            internal readonly Class312 Request;
            internal readonly string Server;
            internal readonly string Session;
            internal readonly Feature Offered;
            internal volatile Feature Enabled;

            internal Negotiation(Class312 request, string server, string session, Feature offered)
            {
                Request = request;
                Server = server;
                Session = session;
                Offered = offered;
            }
        }
    }
}
