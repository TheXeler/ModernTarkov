using System;
using System.IO;
using System.Threading.Tasks;
using HarmonyLib;
using SPT.Common.Http;
using SPT.Custom.Models;
using SPT.Custom.Utils;

namespace ModernTarkov
{
    public sealed partial class Plugin
    {
        [HarmonyPatch(typeof(BundleManager), nameof(BundleManager.DownloadBundle))]
        private static class DownloadBundlePatch
        {
            [HarmonyPostfix]
            private static void Postfix(BundleItem __0, ref Task __result, BundleIndex.Entry __state)
            {
                if (bundleCrcMode.Value == BundleCrcMode.optimize && !RequestHandler.IsLocal && bundleIndex != null)
                    __result = TrackDownload(__result, __0, __state);
            }

            [HarmonyPrefix]
            private static bool Prefix(BundleItem __0, ref Task __result, out BundleIndex.Entry __state)
            {
                __state = default;
                if (RequestHandler.IsLocal || string.IsNullOrWhiteSpace(__0.ModPath) ||
                    string.IsNullOrWhiteSpace(__0.FileName))
                {
                    return true;
                }

                try
                {
                    if (!TryRestoreBundle(__0, out __state))
                    {
                        return true;
                    }
                }
                catch (Exception exception) when (exception is IOException ||
                    exception is UnauthorizedAccessException || exception is ArgumentException ||
                    exception is NotSupportedException)
                {
                    log.LogWarning($"Could not use local bundle {__0.FileName}: {exception.Message}");
                    return true;
                }

                log.LogInfo($"Restored {__0.FileName} from local mod files after verifying the server CRC.");
                __result = Task.CompletedTask;
                return false;
            }

            private static bool TryRestoreBundle(BundleItem bundle, out BundleIndex.Entry restored)
            {
                restored = default;
                var modRoot = Path.GetFullPath(Path.Combine("SPT", "user", "mods"));
                var modDirectory = Path.GetFullPath(Path.Combine("SPT", bundle.ModPath));
                var bundleDirectory = Path.Combine(modDirectory, "bundles");
                var sourcePath = Path.GetFullPath(Path.Combine(bundleDirectory, bundle.FileName));

                var cacheRoot = Path.GetFullPath(Path.Combine("SPT", "user", "cache", "bundles"));
                var destinationPath = Path.GetFullPath(BundleManager.GetBundleFilePath(bundle));
                if (!IsInside(modDirectory, modRoot) || !IsInside(sourcePath, bundleDirectory) ||
                    !IsInside(destinationPath, cacheRoot) || !File.Exists(sourcePath) || File.Exists(destinationPath))
                {
                    return false;
                }

                using var source = File.OpenRead(sourcePath);
                if (source.Length == 0)
                {
                    return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath));
                var stagingPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    uint crc = uint.MaxValue;
                    using (var staging = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write))
                    {
                        var buffer = new byte[64 * 1024];
                        int bytesRead;
                        while ((bytesRead = source.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            crc = Crc32.Update(crc, buffer.AsSpan(0, bytesRead));
                            staging.Write(buffer, 0, bytesRead);
                        }
                    }

                    if (~crc != bundle.Crc)
                    {
                        log.LogWarning($"Local bundle {bundle.FileName} differs from the server CRC. Using the server download.");
                        return false;
                    }

                    var stamp = BundleIndex.Stat(stagingPath);
                    File.Move(stagingPath, destinationPath);
                    restored = new BundleIndex.Entry(destinationPath, stamp.Size, stamp.Utc, bundle.Crc);
                    return true;
                }
                finally
                {
                    File.Delete(stagingPath);
                }
            }

            private static bool IsInside(string path, string directory)
            {
                return path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
