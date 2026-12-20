using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.UI;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ModernTarkov
{
    internal static class TraderAssortments
    {
        private static readonly ConditionalWeakTable<ProfileEndpointFactoryAbstractClass, Session> Sessions =
            new ConditionalWeakTable<ProfileEndpointFactoryAbstractClass, Session>();
        private static readonly AsyncLocal<RequestVersion> VersionToSend = new AsyncLocal<RequestVersion>();

        internal static class VisitPatch
        {
            private static Func<TraderScreensGroup, ISession> getSession;

            internal static void Install(Harmony harmony)
            {
                var screen = typeof(TraderScreensGroup);
                var getter = AccessTools.DeclaredMethod(screen, "get_GInterface223_0", Type.EmptyTypes);
                if (getter == null || getter.IsStatic || getter.ReturnType != typeof(ISession))
                    throw new MissingMethodException(screen.FullName, "get_GInterface223_0");

                var visit = AccessTools.DeclaredMethod(screen, "method_6", new[] { typeof(TraderClass) });
                if (visit?.ReturnType != typeof(void) || visit.IsStatic)
                    throw new MissingMethodException(screen.FullName, "method_6");

                getSession = AccessTools.MethodDelegate<Func<TraderScreensGroup, ISession>>(getter);
                harmony.Patch(visit, prefix: new HarmonyMethod(typeof(VisitPatch), nameof(Prefix)));
            }

            private static void Prefix(TraderScreensGroup __instance, TraderClass __0)
            {
                if (getSession(__instance) is ProfileEndpointFactoryAbstractClass backend &&
                    Uri.TryCreate(backend.Gclass1392_0?.Trading, UriKind.Absolute, out var server) &&
                    ClientVersionPatch.IsEnabled(Feature.Assortments, server))
                    __0?.ResetAssortmentTimeout();
            }
        }

        [HarmonyPatch(typeof(ProfileEndpointFactoryAbstractClass), nameof(ProfileEndpointFactoryAbstractClass.GetTraderAssortment))]
        internal static class RequestPatch
        {
            private static bool Prefix(ProfileEndpointFactoryAbstractClass __instance, string __0,
                ref Task<Result<TraderAssortment>> __result)
            {
                var url = __instance.Gclass1392_0?.Trading + AssortProtocol.PathPrefix + __0;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) ||
                    !ClientVersionPatch.IsEnabled(Feature.Assortments, endpoint))
                    return true;

                __result = Sessions.GetValue(__instance, backend => new Session(backend)).Get(endpoint);
                return false;
            }
        }

        [HarmonyPatch(typeof(DataHandlerClass), "method_3", typeof(Class312))]
        internal static class HeaderPatch
        {
            private static void Postfix(Class312 __0, Dictionary<string, string> __result)
            {
                var request = VersionToSend.Value;
                if (request != null && __result != null &&
                    Uri.TryCreate(__0.CurSelectedURLFull, UriKind.Absolute, out var actual) &&
                    Uri.Compare(actual, request.Endpoint, UriComponents.HttpRequestUrl, UriFormat.UriEscaped,
                        StringComparison.Ordinal) == 0)
                    ClientVersionPatch.TryAddHeader(Feature.Assortments, actual, __result, AssortProtocol.VersionHeader, request.Version);
            }
        }

        private static async Task<Result<JObject>> Send(Class304 backend, Uri endpoint, string version)
        {
            var previous = VersionToSend.Value;
            VersionToSend.Value = new RequestVersion(endpoint, version);
            try
            {
                var request = new LegacyParamsStruct
                {
                    Url = endpoint.AbsoluteUri,
                    ParseInBackground = true,
                    Retries = LegacyParamsStruct.DefaultRetries
                };
                return await backend.method_9<JObject>(request);
            }
            finally { VersionToSend.Value = previous; }
        }

        private sealed class Session
        {
            private readonly Class304 backend;
            private readonly Dictionary<Uri, CachedAssortment> cache = new Dictionary<Uri, CachedAssortment>();
            private readonly Dictionary<Uri, Task<Result<TraderAssortment>>> pending =
                new Dictionary<Uri, Task<Result<TraderAssortment>>>();

            internal Session(Class304 backend) => this.backend = backend;

            internal Task<Result<TraderAssortment>> Get(Uri endpoint)
            {
                TaskCompletionSource<Result<TraderAssortment>> completion;
                CachedAssortment cached;
                lock (cache)
                {
                    if (pending.TryGetValue(endpoint, out var existing))
                    {
                        Plugin.ReportMarket("assort_pending");
                        return existing;
                    }

                    cache.TryGetValue(endpoint, out cached);
                    completion = new TaskCompletionSource<Result<TraderAssortment>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    pending.Add(endpoint, completion.Task);
                }

                _ = Fetch(endpoint, cached, completion);
                return completion.Task;
            }

            private async Task Fetch(Uri endpoint, CachedAssortment cached,
                TaskCompletionSource<Result<TraderAssortment>> completion)
            {
                Result<TraderAssortment> result;
                try
                {
                    result = await Read(endpoint, cached);
                }
                catch (Exception error)
                {
                    lock (cache)
                        pending.Remove(endpoint);
                    completion.TrySetException(error);
                    return;
                }

                lock (cache)
                    pending.Remove(endpoint);
                completion.TrySetResult(result);
            }

            private async Task<Result<TraderAssortment>> Read(Uri endpoint, CachedAssortment cached)
            {
                Plugin.ReportMarket(cached == null ? "assort_cold" : "assort_validate");
                var response = await Send(backend, endpoint, cached?.Version ?? AssortProtocol.ColdRequest);
                if (response.Succeed && response.Value?.Value<bool?>(AssortProtocol.UnchangedField) == true &&
                    (cached == null || cached.Version != response.Value.Value<string>(AssortProtocol.VersionField)))
                    response = await Send(backend, endpoint, AssortProtocol.ColdRequest);

                if (!response.Succeed || response.Value == null)
                    return new Result<TraderAssortment>(null, response.Error, response.ErrorCode);

                var body = response.Value;
                var version = body.Value<string>(AssortProtocol.VersionField);
                if (body.Value<bool?>(AssortProtocol.UnchangedField) == true)
                {
                    if (cached == null || cached.Version != version)
                        return new Result<TraderAssortment>(null, "No matching cached trader assortment");

                    var existing = JsonParserClass.ParseJsonTo<TraderAssortment>(cached.Json);
                    Plugin.ReportMarket("assort_unchanged");
                    if (body.Value<int?>(AssortProtocol.ResupplyField) is int resupply)
                        existing.NextResupply = resupply;
                    return new Result<TraderAssortment>(existing);
                }

                var json = body.ToString(Formatting.None);
                var assortment = JsonParserClass.ParseJsonTo<TraderAssortment>(json);
                if (version?.Length == 64 && assortment?.Items != null)
                {
                    lock (cache)
                        cache[endpoint] = new CachedAssortment(version, json);
                    Plugin.ReportMarket("assort_full");
                }

                return new Result<TraderAssortment>(assortment);
            }
        }

        private sealed class CachedAssortment
        {
            internal readonly string Version;
            internal readonly string Json;

            internal CachedAssortment(string version, string json)
            {
                Version = version;
                Json = json;
            }
        }

        private sealed class RequestVersion
        {
            internal readonly Uri Endpoint;
            internal readonly string Version;

            internal RequestVersion(Uri endpoint, string version)
            {
                Endpoint = endpoint;
                Version = version;
            }
        }
    }
}
