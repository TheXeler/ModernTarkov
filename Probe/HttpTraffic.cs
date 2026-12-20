using System;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Networking;

namespace ModernTarkovProbe
{
    internal sealed class HttpTraffic
    {
        private static readonly ConditionalWeakTable<UnityWebRequest, HttpTraffic> UnityRequests =
            new ConditionalWeakTable<UnityWebRequest, HttpTraffic>();
        private static readonly string[] Routes =
        {
            "/client/ragfair/find", "/client/ragfair/itemMarketPrice", "/client/ragfair/offerfees",
            "/client/ragfair", "/fika/presence/set", "/fika/presence/get", "/fika/presence/setget",
            "/client/game/profile/items/moving", "/client/game/profile/list", "/client/game/profile/select",
            "/client/game/bot/generate", "/client/game/keepalive", "/client/items/prices", "/client/items",
            "/client/insurance/items/list/cost", "/client/trading/api/getTraderAssort", "/client/trading",
            "/client/raid/configuration", "/client/match/local/start", "/client/match/local/end", "/client/match",
            "/client/profile", "/client/quest", "/client/hideout", "/client/mail", "/client/friend",
            "/client/dialogue", "/client/achievement", "/client", "/singleplayer", "/fika", "/launcher",
            "/files", "/bundles"
        };

        private readonly DateTime utc = DateTime.UtcNow;
        private readonly long start = Stopwatch.GetTimestamp();
        private readonly TrafficReport report;
        private readonly string transport;
        private readonly string target;
        private readonly string method;
        private readonly string route;
        private readonly long? plannedUpload;
        private readonly long? timingId;
        private readonly string timingSubject;
        private readonly TimingSpan responseTiming;
        private int completed;

        private HttpTraffic(TrafficReport report, string transport, Uri uri, string method, long? plannedUpload)
        {
            this.report = report;
            this.transport = transport;
            target = uri.IsLoopback ? "loopback" : "non-loopback";
            this.method = method is "GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "HEAD" or "OPTIONS"
                ? method : "other";
            route = Classify(uri.AbsolutePath);
            this.plannedUpload = plannedUpload;
            if (report.Timing is TimingReport timing)
            {
                timingId = timing.NextHttpId();
                timingSubject = transport + " " + route;
                responseTiming = timing.Begin("http_response", timingSubject, timingId);
            }
        }

        internal static string Classify(string path)
        {
            foreach (var route in Routes)
            {
                if (path.Equals(route, StringComparison.OrdinalIgnoreCase) ||
                    (path.Length > route.Length && path[route.Length] == '/' &&
                     path.StartsWith(route, StringComparison.OrdinalIgnoreCase)))
                    return route;
            }

            return path.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase) ? "/bundles" : "other";
        }

        private static HttpTraffic Begin(string transport, Uri uri, string method, long? plannedUpload = null)
        {
            var report = Plugin.Report;
            return report != null && uri != null && uri.IsAbsoluteUri &&
                   (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? new HttpTraffic(report, transport, uri, method, plannedUpload) : null;
        }

        private void Finish(string outcome, long? upload, long? download, string source, TimingStamp? observed = null)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0)
                return;

            var elapsed = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            if (responseTiming.IsActive)
                responseTiming.End(source + ":" + outcome, observed);
            report.Add(new TrafficSample(utc, transport, target, method, route, outcome, elapsed,
                upload, download));
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(HttpTraffic), name);

        internal static bool InstallUnity(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(UnityWebRequest), nameof(UnityWebRequest.Dispose)),
                Hook(nameof(BeforeUnityDispose)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(UnityWebRequest), nameof(UnityWebRequest.SendWebRequest)),
                Hook(nameof(BeginUnity)), Hook(nameof(ObserveUnity)), finalizer: Hook(nameof(OnSendException)));
            return true;
        }

        internal static bool InstallUnityDispatch(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(AsyncOperation), "InvokeCompletionEvent"),
                Hook(nameof(BeginUnityDispatch)), finalizer: Hook(nameof(EndUnityDispatch)));
            return true;
        }

        private static void BeginUnityDispatch(AsyncOperation __instance, out TimingSpan __state)
        {
            __state = default;
            if (__instance is UnityWebRequestAsyncOperation operation && operation.webRequest != null &&
                UnityRequests.TryGetValue(operation.webRequest, out var sample) && sample.timingId.HasValue)
                __state = sample.report.Timing.Begin("unity_dispatch", sample.timingSubject, sample.timingId);
        }

        private static void EndUnityDispatch(TimingSpan __state, Exception __exception) =>
            __state.End(__exception == null ? "ok" : "exception");

        internal static bool InstallHttpClient(Harmony harmony)
        {
            var send = AccessTools.DeclaredMethod(typeof(HttpClient), nameof(HttpClient.SendAsync),
                new[] { typeof(HttpRequestMessage), typeof(HttpCompletionOption), typeof(CancellationToken) });
            harmony.Patch(send, Hook(nameof(BeginHttpClient)), Hook(nameof(ObserveHttpClient)),
                finalizer: Hook(nameof(OnSendException)));
            return true;
        }

        internal static bool InstallEftWebRequest(Harmony harmony)
        {
            var send = AccessTools.DeclaredMethod(typeof(Class319), nameof(Class319.WaitResponse));
            harmony.Patch(send, Hook(nameof(BeginEftWebRequest)), Hook(nameof(ObserveEftWebRequest)),
                finalizer: Hook(nameof(OnSendException)));
            return true;
        }

        private static void BeginUnity(UnityWebRequest __instance, out HttpTraffic __state)
        {
            __state = null;
            try
            {
                if (Uri.TryCreate(__instance.url, UriKind.Absolute, out var uri))
                    __state = Begin("Unity HTTP", uri, __instance.method);
            }
            catch (Exception exception) { Plugin.Warn(exception); }
        }

        private static void ObserveUnity(UnityWebRequest __instance, UnityWebRequestAsyncOperation __result,
            HttpTraffic __state)
        {
            if (__state == null || __result == null)
                return;

            try
            {
                UnityRequests.Add(__instance, __state);
                __result.completed += _ => FinishUnity(__instance, __state, false);
            }
            catch (Exception exception) { Plugin.Warn(exception); }
        }

        private static void BeforeUnityDispose(UnityWebRequest __instance)
        {
            if (__instance != null && UnityRequests.TryGetValue(__instance, out var sample))
                FinishUnity(__instance, sample, true);
        }

        private static void FinishUnity(UnityWebRequest request, HttpTraffic sample, bool disposing)
        {
            if (!UnityRequests.Remove(request))
                return;

            try
            {
                var observed = sample.report.Timing?.Stamp();
                var status = request.responseCode;
                var outcome = status > 0 ? status.ToString() : "network_error";
                if (disposing && !request.isDone)
                    outcome = "canceled";
                sample.Finish(outcome, (long)request.uploadedBytes, (long)request.downloadedBytes,
                    disposing ? "dispose" : "completed", observed);
            }
            catch (Exception exception)
            {
                Plugin.Warn(exception);
                sample.Finish("unavailable", null, null, disposing ? "dispose" : "completed");
            }
        }

        private static void BeginHttpClient(HttpRequestMessage __0, out HttpTraffic __state)
        {
            __state = null;
            try
            {
                __state = Begin(".NET HTTP", __0?.RequestUri, __0?.Method.Method,
                    __0?.Content == null ? 0 : __0.Content.Headers.ContentLength);
            }
            catch (Exception exception) { Plugin.Warn(exception); }
        }

        private static void ObserveHttpClient(Task<HttpResponseMessage> __result, HttpTraffic __state) =>
            __state?.Observe(__result, (sample, response) =>
                sample.Finish(((int)response.StatusCode).ToString(), sample.plannedUpload,
                    response.Content?.Headers.ContentLength, "task"));

        private static void BeginEftWebRequest(string __0, byte[] __1, out HttpTraffic __state)
        {
            __state = null;
            try
            {
                if (Uri.TryCreate(__0, UriKind.Absolute, out var uri))
                    __state = Begin("EFT WebRequest", uri, "POST", __1?.LongLength);
            }
            catch (Exception exception) { Plugin.Warn(exception); }
        }

        private static void ObserveEftWebRequest(Task<GClass650> __result, HttpTraffic __state) =>
            __state?.Observe(__result, (sample, response) =>
                sample.Finish(response.responseCode > 0 ? response.responseCode.ToString() : "network_error",
                    response.responseCode > 0 ? sample.plannedUpload : null,
                    response.responseDataLength >= 0 ? response.responseDataLength : (long?)null, "task"));

        private void Observe<T>(Task<T> task, Action<HttpTraffic, T> onSuccess)
        {
            if (task == null)
                return;

            try
            {
                _ = task.ContinueWith(result =>
                {
                    try
                    {
                        if (result.Status == TaskStatus.RanToCompletion)
                            onSuccess(this, result.Result);
                        else
                            Finish(result.IsCanceled ? "canceled" : "network_error", null, null, "task");
                    }
                    catch (Exception exception)
                    {
                        Plugin.Warn(exception);
                        Finish("unavailable", null, null, "task");
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (Exception exception) { Plugin.Warn(exception); }
        }

        private static void OnSendException(Exception __exception, HttpTraffic __state)
        {
            if (__exception != null)
                __state?.Finish("send_error", null, null, "send");
        }
    }
}
