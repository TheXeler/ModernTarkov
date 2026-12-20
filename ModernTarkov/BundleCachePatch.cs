using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using SPT.Common.Http;
using SPT.Custom.Models;
using SPT.Custom.Utils;

namespace ModernTarkov
{
    public sealed partial class Plugin
    {
        private static readonly ConcurrentDictionary<string, BundleIndex.Entry> Verified =
            new ConcurrentDictionary<string, BundleIndex.Entry>(StringComparer.Ordinal);
        private static readonly Lazy<Task> Scan = new Lazy<Task>(() => Task.Run(ScanBundles));
        private static readonly object SaveLock = new object();
        private static BundleIndex bundleIndex;
        private static volatile string digest;
        private static volatile string serverDigest;
        private static int revision;

        internal static string BundleDigest => bundleCrcMode.Value == BundleCrcMode.optimize && !RequestHandler.IsLocal
            ? digest ?? "pending" : null;

        internal static void CheckBundleDigest(string remote)
        {
            serverDigest = remote;
            LogBundleDigest();
        }

        private static void LogBundleDigest()
        {
            var remote = serverDigest;
            var local = digest;
            if (remote != null && local != null)
                log.LogInfo($"Bundle CRC list: client {local}, server {remote}, match={local == remote}.");
        }

        private static void ScanBundles()
        {
            try
            {
                bundleIndex = new BundleIndex("SPT/user/cache/ModernTarkov/client", message => log.LogWarning(message));
                var bundles = BundleManager.Bundles.Values;
                int hits = 0;
                Parallel.ForEach(bundles, new ParallelOptions { MaxDegreeOfParallelism = 4 }, bundle =>
                {
                    if (Verify(bundle, true)) Interlocked.Increment(ref hits);
                });
                SaveBundles();
                log.LogInfo($"Bundle CRCs: {hits} reused, {Verified.Count}/{bundles.Count} indexed.");
            }
            catch (Exception ex)
            {
                log.LogWarning($"Bundle scan failed, using SPT checks for unverified files: {ex.Message}");
            }
        }

        private static bool Verify(BundleItem bundle, bool reuse)
        {
            try
            {
                var path = BundleManager.GetBundleFilePath(bundle);
                var stamp = BundleIndex.Stat(path);
                if (stamp.Size == 0) return false;
                var key = bundle.FileName.Replace('\\', '/');
                if (reuse && bundleIndex.TryReuse(stamp, out var cached) && cached.Crc == bundle.Crc)
                {
                    Verified[key] = cached;
                    return true;
                }

                var measured = BundleVerifier.Measure(stamp);
                if (measured.HasValue) Verified[key] = measured.Value;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }

        private static void SaveBundles()
        {
            lock (SaveLock)
            {
                var snapshot = Verified.ToArray();
                var crc = bundleIndex.Save(snapshot);
                digest = snapshot.Length == BundleManager.Bundles.Count ? crc : null;
                LogBundleDigest();
            }
        }

        [HarmonyPatch(typeof(BundleManager), nameof(BundleManager.ShouldAcquire))]
        private static class ShouldAcquirePatch
        {
            [HarmonyPrefix]
            private static bool Prefix(BundleItem __0, ref Task<bool> __result)
            {
                var mode = bundleCrcMode.Value;
                if (mode == BundleCrcMode.@false || RequestHandler.IsLocal) return true;
                if (mode == BundleCrcMode.optimize && !Scan.Value.IsCompleted)
                {
                    __result = AfterScan(Scan.Value, __0);
                    return false;
                }

                try
                {
                    if (mode == BundleCrcMode.@true)
                    {
                        var file = new FileInfo(BundleManager.GetBundleFilePath(__0));
                        if (!file.Exists || file.Length == 0) return true;
                        __result = Task.FromResult(false);
                        return false;
                    }

                    var key = __0.FileName.Replace('\\', '/');
                    if (!Verified.TryGetValue(key, out var entry) ||
                        !entry.Matches(BundleIndex.Stat(BundleManager.GetBundleFilePath(__0)))) return true;
                    __result = Task.FromResult(entry.Crc != __0.Crc); // Always compare the current manifest.
                    return false;
                }
                catch (IOException) { return true; }
                catch (UnauthorizedAccessException) { return true; }
            }

            private static async Task<bool> AfterScan(Task scan, BundleItem bundle)
            {
                await scan;
                // Re-enter once with the scan complete so misses follow SPT's original code.
                return await BundleManager.ShouldAcquire(bundle);
            }
        }

        private static async Task TrackDownload(Task download, BundleItem bundle, BundleIndex.Entry restored)
        {
            await download.ConfigureAwait(false);
            try
            {
                var key = bundle.FileName.Replace('\\', '/');
                Verified.TryRemove(key, out _);
                digest = null;
                if (restored.Size > 0 && restored.Matches(BundleIndex.Stat(BundleManager.GetBundleFilePath(bundle))))
                    Verified[key] = restored;
                else
                    await Task.Run(() => Verify(bundle, false)).ConfigureAwait(false);
                var current = Interlocked.Increment(ref revision);
                _ = SaveAfterDownloads(current);
            }
            catch (Exception ex) { log.LogWarning($"Bundle index update failed: {ex.Message}"); }
        }

        private static async Task SaveAfterDownloads(int current)
        {
            try
            {
                await Task.Delay(750).ConfigureAwait(false);
                if (current == Volatile.Read(ref revision)) SaveBundles();
            }
            catch (Exception ex) { log.LogWarning($"Bundle index save failed: {ex.Message}"); }
        }
    }
}
