using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using Comfort.Common;
using EFT.UI.Ragfair;
using HarmonyLib;
using Newtonsoft.Json;

namespace ModernTarkov
{
    internal static class MarketCategories
    {
        private static readonly ConditionalWeakTable<object, Cache> Sessions = new ConditionalWeakTable<object, Cache>();
        private static readonly AsyncLocal<(Uri Endpoint, string Token)> Active = new AsyncLocal<(Uri, string)>();

        private sealed class Cache
        {
            internal volatile Snapshot Last;
        }

        internal sealed class Snapshot
        {
            internal readonly string Token;
            internal readonly Dictionary<string, int> Counts;
            internal Snapshot(string token, Dictionary<string, int> counts)
            {
                Token = token;
                Counts = new Dictionary<string, int>(counts, StringComparer.Ordinal);
            }
        }

        internal sealed class Page : OffersList
        {
            [JsonProperty(VersionProtocol.CategoriesVersion)] public string Token { get; set; }
            [JsonProperty(VersionProtocol.CategoriesBase)] public string Baseline { get; set; }
            [JsonProperty(VersionProtocol.CategoriesRemoved)] public string[] Removed { get; set; }
            [JsonProperty(VersionProtocol.CategoriesCount)] public int Size { get; set; }
            [JsonProperty(VersionProtocol.PackedField)] public string Packed { get; set; }
        }

        internal static void Install(ManualLogSource logger)
        {
            var harmony = new Harmony(Plugin.PluginId + ".market-categories");
            try
            {
                var search = AccessTools.DeclaredMethod(typeof(Class308), "GetOffers");
                var headers = AccessTools.DeclaredMethod(typeof(DataHandlerClass), "method_3", new[] { typeof(Class312) });
                if (search?.ReturnType != typeof(Task<Result<OffersList>>) || search.IsStatic ||
                    headers?.ReturnType != typeof(Dictionary<string, string>))
                    throw new MissingMethodException("Unexpected market search signature.");
                harmony.Patch(headers, postfix: new HarmonyMethod(typeof(MarketCategories), nameof(Header)));
                harmony.Patch(search, transpiler: new HarmonyMethod(typeof(MarketCategories), nameof(ReplaceSend)));
                ClientVersionPatch.Register(Feature.MarketCategories | Feature.PackedCategories);
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                logger.LogWarning($"Skipping market category deltas: {error.Message}");
            }
        }

        private static IEnumerable<CodeInstruction> ReplaceSend(IEnumerable<CodeInstruction> source)
        {
            var code = source.ToList();
            var send = code.Single(i => i.opcode == OpCodes.Call && i.operand is MethodInfo method &&
                method.DeclaringType == typeof(Class304) && method.Name == "method_5" &&
                method.ReturnType == typeof(Task) && method.IsGenericMethod &&
                method.GetGenericArguments().Single() == typeof(OffersList));
            send.operand = AccessTools.DeclaredMethod(typeof(MarketCategories), nameof(Send));
            return code;
        }

        private static void Header(Class312 __0, Dictionary<string, string> __result)
        {
            var (endpoint, token) = Active.Value;
            if (endpoint != null && __result != null && Uri.TryCreate(__0.CurSelectedURLFull, UriKind.Absolute, out var url)
                && endpoint == url &&
                ClientVersionPatch.TryAddHeader(Feature.MarketCategories, url, __result, VersionProtocol.CategoriesHeader, token) &&
                ClientVersionPatch.IsEnabled(Feature.PackedCategories, url))
                __result[VersionProtocol.PackedHeader] = "1";
        }

        private static Task Send(Class304 backend, LegacyParamsStruct request, Callback<OffersList> callback)
        {
            if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var url) ||
                !url.AbsolutePath.EndsWith(VersionProtocol.SearchPath, StringComparison.Ordinal) ||
                !(ClientVersionPatch.ConnectionFor(Feature.MarketCategories, url) is object connection))
                return backend.method_5(request, callback);

            var cache = Sessions.GetValue(connection, _ => new Cache());
            var prior = cache.Last;
            var previous = Active.Value;
            Active.Value = (url, prior?.Token ?? "1");
            try
            {
                return backend.method_5<Page>(request, result =>
                {
                    var saved = Active.Value;
                    Active.Value = default;
                    try
                    {
                        if (!result.Succeed || result.Value == null)
                        {
                            callback(new Result<OffersList>(result.Value, result.Error, result.ErrorCode));
                            return;
                        }
                        var page = result.Value;
                        if ((page.Packed != null && !ClientVersionPatch.IsEnabled(Feature.PackedCategories, url)) ||
                            !Restore(page, prior))
                        {
                            cache.Last = null;
                            Plugin.ReportMarket("categories_retry");
                            _ = backend.method_5(request, callback);
                            return;
                        }
                        if (page.Token != null)
                        {
                            cache.Last = new Snapshot(page.Token, page.categories);
                            Plugin.ReportMarket(page.Baseline == null ? "categories_full" : "categories_delta");
                        }
                        callback(new Result<OffersList>(page));
                    }
                    finally { Active.Value = saved; }
                });
            }
            finally { Active.Value = previous; }
        }

        internal static bool Restore(Page page, Snapshot prior)
        {
            if (page.Packed != null && !Unpack(page)) return false;
            if (page.Token == null && page.Baseline == null && page.Removed == null)
                return true;
            if (!Guid.TryParseExact(page.Token, "N", out _) || page.categories == null ||
                page.Size < 128 || page.Size > 32768)
                return false;
            if (page.Baseline == null)
                return page.Removed == null && page.categories.Count == page.Size;
            if (prior == null || prior.Token != page.Baseline || page.Removed == null)
                return false;
            var counts = new Dictionary<string, int>(prior.Counts, StringComparer.Ordinal);
            foreach (var key in page.Removed)
                if (key == null || page.categories.ContainsKey(key) || !counts.Remove(key))
                    return false;
            foreach (var pair in page.categories)
                counts[pair.Key] = pair.Value;
            if (counts.Count != page.Size) return false;
            page.categories = counts;
            return true;
        }

        private static bool Unpack(Page page)
        {
            if (page.Token == null || page.categories?.Count > 0 || page.Packed.Length > 699052)
                return false;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(page.Packed); }
            catch (FormatException) { return false; }
            int n = bytes.Length / 16;
            if (n < 128 || n > page.Size || n > 32768 || bytes.Length != n * 16) return false;
            var entries = new Dictionary<string, int>(n, StringComparer.Ordinal);
            const string alphabet = "0123456789abcdef";
            var chars = new char[24];
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < 12; j++)
                {
                    byte b = bytes[i * 12 + j];
                    chars[j * 2] = alphabet[b >> 4];
                    chars[j * 2 + 1] = alphabet[b & 15];
                }
                int count = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(n * 12 + i * 4));
                if (count < 0 || !entries.TryAdd(new string(chars), count)) return false;
            }
            page.categories = entries;
            page.Packed = null;
            return true;
        }
    }
}
