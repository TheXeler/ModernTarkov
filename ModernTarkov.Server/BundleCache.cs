using System.Collections.Concurrent;
using HarmonyLib;
using SPTarkov.Server.Core.Loaders;
using SPTarkov.Server.Core.Services;
using SPTarkov.Server.Core.Models.Utils;

namespace ModernTarkov.Server;

internal static class BundleCache
{
    private static readonly ConcurrentDictionary<string, BundleIndex.Entry> Verified = new(StringComparer.Ordinal);
    private static readonly Lazy<BundleIndex> Index = new(() =>
        new BundleIndex("user/cache/ModernTarkov/server", message => Console.WriteLine($"[ModernTarkov] {message}")));
    private static int installed;
    private static int hits;
    internal static string? Digest { get; private set; }

    // SPT loads bundles in Parallel.ForEachAsync before invoking IOnLoad.
    internal static void InstallEarly()
    {
        if (Interlocked.Exchange(ref installed, 1) != 0) return;
        try
        {
            var method = AccessTools.DeclaredMethod(typeof(BundleHashCacheService), "CalculateHash", [typeof(string)]);
            if (method?.ReturnType != typeof(Task<uint>)) throw new MissingMethodException("CalculateHash");
            new Harmony(ModMetadata.Id + ".bundles").Patch(method,
                prefix: new HarmonyMethod(typeof(BundleCache), nameof(BeforeHash)),
                postfix: new HarmonyMethod(typeof(BundleCache), nameof(AfterHash)));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ModernTarkov] Bundle cache unavailable: {ex.Message}");
        }
    }

    private static bool BeforeHash(string __0, ref Task<uint> __result, out BundleIndex.Entry __state)
    {
        __state = default;
        try
        {
            var stamp = BundleIndex.Stat(__0);
            if (Index.Value.TryReuse(stamp, out var cached))
            {
                Verified[stamp.Path] = cached;
                Interlocked.Increment(ref hits);
                __result = Task.FromResult(cached.Crc);
                return false;
            }
            __state = stamp;
        }
        catch (Exception) { /* SPT handles inaccessible paths. */ }
        return true;
    }

    private static void AfterHash(BundleIndex.Entry __state, ref Task<uint> __result)
    {
        if (__state.Size > 0) __result = Record(__state, __result);
    }

    private static async Task<uint> Record(BundleIndex.Entry stamp, Task<uint> hash)
    {
        var crc = await hash.ConfigureAwait(false);
        try
        {
            if (stamp.Matches(BundleIndex.Stat(stamp.Path))) Verified[stamp.Path] = stamp.WithCrc(crc);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return crc;
    }

    internal static void Publish(BundleLoader loader, ISptLogger<Mod> logger)
    {
        try
        {
            var entries = new Dictionary<string, BundleIndex.Entry>(StringComparer.Ordinal);
            var bundles = loader.GetBundles();
            foreach (var bundle in bundles)
            {
                var path = Path.GetFullPath(Path.Combine(bundle.ModPath, "bundles", bundle.FileName));
                if (Verified.TryGetValue(path, out var entry) && entry.Crc == bundle.Crc)
                    entries.Add(bundle.FileName.Replace('\\', '/'), entry);
            }

            var digest = Index.Value.Save(entries);
            if (entries.Count == bundles.Count) Digest = digest;
            logger.Info($"ModernTarkov bundles: {hits} reused, {entries.Count}/{bundles.Count} indexed, CRC {Digest ?? "unavailable"}.");
        }
        catch (Exception ex)
        {
            logger.Warning("ModernTarkov bundle index unavailable.", ex);
        }
    }
}
