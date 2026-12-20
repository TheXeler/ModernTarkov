using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using HarmonyLib;
using Newtonsoft.Json;

namespace ModernTarkov
{
    internal static class TraderPrices
    {
        private static readonly ConcurrentDictionary<string, Lazy<PriceCache>> Servers =
            new ConcurrentDictionary<string, Lazy<PriceCache>>(StringComparer.Ordinal);
        private static readonly AsyncLocal<PriceOffer> OfferedVersion = new AsyncLocal<PriceOffer>();

        [ThreadStatic]
        private static bool invokingOriginal;

        [HarmonyPatch(typeof(ProfileEndpointFactoryAbstractClass), nameof(ProfileEndpointFactoryAbstractClass.GetSupplyData))]
        internal static class SupplyDataPatch
        {
            private static bool Prefix(ProfileEndpointFactoryAbstractClass __instance, string __0,
                ref Task<Result<SupplyData>> __result)
            {
                if (invokingOriginal || !Uri.TryCreate(__instance.Gclass1392_0?.Main, UriKind.Absolute, out var url) ||
                    !ClientVersionPatch.IsEnabled(Feature.Prices, url))
                    return true;

                var server = ServerKey(url, url.AbsolutePath.Length);
                var cache = Servers.GetOrAdd(server, key => new Lazy<PriceCache>(() => new PriceCache(key))).Value;
                __result = Fetch(__instance, __0, cache);
                return false;
            }
        }

        [HarmonyPatch(typeof(DataHandlerClass), "method_3", typeof(Class312))]
        internal static class PriceHeaderPatch
        {
            private static void Postfix(Class312 __0, Dictionary<string, string> __result)
            {
                var offer = OfferedVersion.Value;
                if (offer == null || __result == null || !Uri.TryCreate(__0.CurSelectedURLFull, UriKind.Absolute, out var url))
                    return;

                var path = url.AbsolutePath;
                var routeStart = path.LastIndexOf(PriceProtocol.PathPrefix, StringComparison.Ordinal);
                if (routeStart >= 0 && ServerKey(url, routeStart) == offer.Server &&
                    ClientVersionPatch.TryAddHeader(Feature.Prices, url, __result, PriceProtocol.VersionHeader, offer.Table.Version))
                    offer.Sent = true;
            }
        }

        private static string ServerKey(Uri url, int pathLength) =>
            url.GetLeftPart(UriPartial.Authority) + url.AbsolutePath.Substring(0, pathLength).TrimEnd('/');

        private static async Task<Result<SupplyData>> Fetch(ProfileEndpointFactoryAbstractClass endpoint,
            string trader, PriceCache cache)
        {
            await cache.Loaded;
            if (cache.Current == null)
            {
                // A cold login can request every trader at once. Let the first response populate the shared table.
                await cache.FirstRequest.WaitAsync();
                if (cache.Current == null)
                {
                    try { return await Request(endpoint, trader, cache, null); }
                    finally { cache.FirstRequest.Release(); }
                }

                cache.FirstRequest.Release();
            }

            return await Request(endpoint, trader, cache, cache.Current);
        }

        private static Task<Result<SupplyData>> Send(ProfileEndpointFactoryAbstractClass endpoint, string trader,
            PriceOffer offer)
        {
            var previous = OfferedVersion.Value;
            OfferedVersion.Value = offer;
            invokingOriginal = true;
            try { return endpoint.GetSupplyData(trader); }
            finally
            {
                invokingOriginal = false;
                OfferedVersion.Value = previous;
            }
        }

        private static async Task<Result<SupplyData>> Request(ProfileEndpointFactoryAbstractClass endpoint,
            string trader, PriceCache cache, PriceTable table)
        {
            var offer = table == null ? null : new PriceOffer(cache.Server, table);
            var result = await Send(endpoint, trader, offer);
            if (!result.Succeed || result.Value == null)
                return result;

            var supply = result.Value;
            if (supply.MarketPrices == null && supply.CurrencyCourses == null && offer?.Sent == true)
            {
                supply.MarketPrices = new Dictionary<string, double>(table.Prices, StringComparer.Ordinal);
                supply.CurrencyCourses = new Dictionary<string, double>(table.Currencies, StringComparer.Ordinal);
            }
            else if (supply.MarketPrices?.Count > 0 && supply.CurrencyCourses?.Count > 0)
            {
                cache.Remember(supply.MarketPrices, supply.CurrencyCourses);
            }

            return result;
        }

        private sealed class PriceOffer
        {
            internal readonly string Server;
            internal readonly PriceTable Table;
            internal volatile bool Sent;

            internal PriceOffer(string server, PriceTable table)
            {
                Server = server;
                Table = table;
            }
        }

        private sealed class PriceCache
        {
            internal readonly string Server;
            internal readonly Task Loaded;
            internal readonly SemaphoreSlim FirstRequest = new SemaphoreSlim(1, 1);
            private readonly string path;
            private readonly object fileGate = new object();
            private PriceTable current;

            internal PriceTable Current => Volatile.Read(ref current);

            internal PriceCache(string server)
            {
                Server = server;
                using var sha = SHA256.Create();
                var fileName = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(server))).Replace("-", string.Empty);
                path = Path.Combine(BepInEx.Paths.CachePath, "ModernTarkov", fileName + ".json");
                Loaded = Task.Run(Load);
            }

            internal void Remember(Dictionary<string, double> prices, Dictionary<string, double> currencies)
            {
                var latest = new PriceTable(prices, currencies);
                if (Current?.Version == latest.Version)
                    return;

                Volatile.Write(ref current, latest);
                _ = Task.Run(() => Save(latest));
            }

            private void Load()
            {
                try
                {
                    if (!File.Exists(path))
                        return;

                    var table = JsonConvert.DeserializeObject<PriceTable>(File.ReadAllText(path));
                    if (table?.Prices?.Count > 0 && table.Currencies?.Count > 0 &&
                        table.Version == PriceProtocol.Version(table.Prices, table.Currencies))
                        Volatile.Write(ref current, table);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is JsonException)
                {
                    // Treat unreadable or invalid cache files as a cold start.
                }
            }

            private void Save(PriceTable table)
            {
                lock (fileGate)
                {
                    if (!ReferenceEquals(Current, table))
                        return;

                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        var pending = path + ".tmp";
                        File.WriteAllText(pending, JsonConvert.SerializeObject(table));
                        if (File.Exists(path))
                            File.Replace(pending, path, null);
                        else
                            File.Move(pending, path);
                    }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is JsonException)
                    {
                        // The in-memory price table remains available.
                    }
                }
            }
        }

        private sealed class PriceTable
        {
            public string Version { get; set; }
            public Dictionary<string, double> Prices { get; set; }
            public Dictionary<string, double> Currencies { get; set; }

            public PriceTable() { }

            internal PriceTable(Dictionary<string, double> prices, Dictionary<string, double> currencies)
            {
                Version = PriceProtocol.Version(prices, currencies);
                Prices = new Dictionary<string, double>(prices, StringComparer.Ordinal);
                Currencies = new Dictionary<string, double>(currencies, StringComparer.Ordinal);
            }
        }
    }
}
