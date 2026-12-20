using HarmonyLib;
using SPTarkov.Server.Core.Models.Common;
using Microsoft.AspNetCore.Http;
using SPTarkov.Server.Core.Servers.Http;

namespace ModernTarkov.Server;

internal static class ProtocolNegotiation
{
    private static Feature available;

    internal static System.Reflection.MethodInfo HttpHandler =>
#if SPT41
        AccessTools.DeclaredMethod(typeof(SptHttpListener), nameof(SptHttpListener.HandleAsync),
            [typeof(MongoId), typeof(HttpContext), typeof(CancellationToken)])
#else
        AccessTools.DeclaredMethod(typeof(SptHttpListener), nameof(SptHttpListener.Handle),
            [typeof(MongoId), typeof(HttpContext)])
#endif
        ?? throw new MissingMethodException("SPT HTTP handler");

    internal static void Install(Harmony harmony, Feature features)
    {
        var handle = ProtocolNegotiation.HttpHandler;
        harmony.Patch(handle, prefix: new HarmonyMethod(typeof(ProtocolNegotiation), nameof(Acknowledge)));
        available = NetworkFeatures.Normalize(features);
    }

    private static void Acknowledge(MongoId __0, HttpContext __1)
    {
        if (!string.Equals(__1.Request.Path.Value, VersionProtocol.StartPath, StringComparison.Ordinal))
            return;

        ExtractionRouter.Login(__0, false);
#if !SPT41
        DeploymentRouter.Login(__0, false);
#endif
        if (!__1.Request.Headers.ContainsKey(VersionProtocol.Header)) return;
        __1.Response.Headers[VersionProtocol.ServerVersionHeader] = VersionProtocol.Current;
        var requested = __1.Request.Headers[NetworkFeatures.RequestHeader];
        if (AcceptsOptimizedResponses(__1.Request) && requested.Count == 1 &&
            NetworkFeatures.TrySelect(requested[0], available, out var enabled))
        {
#if !SPT41
            if (!__1.Request.Headers.ContainsKey(BundleIndex.Header) || BundleCache.Digest == null)
                enabled &= ~Feature.BundleDigest;
#endif
            __1.Response.Headers[VersionProtocol.AcceptedHeader] = VersionProtocol.Current;
            __1.Response.Headers[NetworkFeatures.ResponseHeader] = NetworkFeatures.Encode(enabled);
            if ((enabled & Feature.EmergencyExtract) != 0) ExtractionRouter.Login(__0, true);
#if !SPT41
            if ((enabled & Feature.FikaDeployment) != 0)
                DeploymentRouter.Login(__0, true, (enabled & Feature.FikaContinuity) != 0);
            if ((enabled & Feature.BundleDigest) != 0 && BundleCache.Digest is { } digest)
                __1.Response.Headers[BundleIndex.Header] = digest;
#endif
        }
    }

    internal static bool Supports(Feature feature) => (available & feature) == feature;

    internal static bool AcceptsOptimizedResponses(HttpRequest request, Feature feature = Feature.None)
    {
        var reported = request.Headers[VersionProtocol.Header];
        return Supports(feature) && reported.Count == 1 && VersionProtocol.IsCompatible(reported[0]);
    }
}
