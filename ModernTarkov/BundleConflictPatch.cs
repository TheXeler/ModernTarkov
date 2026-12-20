using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Diz.Resources;
using HarmonyLib;
using SPT.Custom.Utils;

namespace ModernTarkov
{
    public sealed partial class Plugin
    {
        private static class BundleConflictPatch
        {
            private static FieldInfo helpers;
            private static BundleConflictMode mode;

            internal static void Install(BundleConflictMode setting)
            {
                if (setting == BundleConflictMode.Off) return;
                try
                {
                    var init = AccessTools.Method(typeof(SPT.Custom.Patches.EasyAssetsPatch), "Init", new[] {
                        typeof(EasyAssets), typeof(IBundleLock), typeof(string), typeof(string), typeof(string),
                        typeof(Func<string, bool>), typeof(Func<string, Task>) });
                    helpers = AccessTools.GetDeclaredFields(typeof(EasyAssets))
                        .Single(f => !f.IsStatic && f.FieldType == typeof(EasyAssetHelperClass[]));
                    if (init == null || !init.IsStatic || init.ReturnType != typeof(Task<EasyAssets>) ||
                        AccessTools.Field(typeof(EasyAssetHelperClass), "String_1")?.FieldType != typeof(string))
                        throw new MissingMemberException("Unexpected EasyAssets signature");
                    mode = setting;
                    new Harmony(PluginId + ".bundle-conflicts").Patch(init,
                        postfix: new HarmonyMethod(typeof(BundleConflictPatch), nameof(Postfix)));
                    log.LogInfo($"BundleConflictMode = {mode}");
                }
                catch (Exception ex) { log.LogWarning($"CAB compatibility disabled: {ex.Message}"); }
            }

            private static void Postfix(ref Task<EasyAssets> __result) => __result = AfterSync(__result);

            private static async Task<EasyAssets> AfterSync(Task<EasyAssets> original)
            {
                // Propagate SPT failures. Only the optional compatibility pass may fall back.
                var assets = await original;
                try
                {
                    var bundles = (EasyAssetHelperClass[])helpers.GetValue(assets);
                    var paths = new Dictionary<string, string>();
                    var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var bundle in bundles)
                    {
                        if (bundle == null || !BundleManager.Bundles.TryGetValue(bundle.Key, out var item)) continue;
                        foreach (var key in item.Dependencies ?? Array.Empty<string>()) dependencies.Add(key.Replace('\\', '/'));
                        var path = Path.GetFullPath(bundle.String_1);
                        if (string.Equals(path, Path.GetFullPath(BundleManager.GetBundleFilePath(item)), StringComparison.OrdinalIgnoreCase))
                            paths[bundle.Key.Replace('\\', '/')] = path;
                    }
#if SPT41
                    var root = Path.GetFullPath("SPT_Runtime/user/cache/ModernTarkov/BundleCompatibility");
#else
                    var root = Path.GetFullPath("SPT/user/cache/ModernTarkov/BundleCompatibility");
#endif
                    var redirects = await Task.Run(() => BundleConflicts.Scan(root, paths, dependencies, mode, s => log.LogInfo(s)));
                    foreach (var bundle in bundles)
                    {
                        if (bundle == null) continue;
                        var key = bundle.Key.Replace('\\', '/');
                        if (redirects.TryGetValue(key, out var copy) && paths[key] == Path.GetFullPath(bundle.String_1))
                            bundle.String_1 = copy;
                    }
                }
                catch (Exception ex) { log.LogWarning($"CAB compatibility pass failed: {ex.Message}"); }
                return assets;
            }
        }
    }
}
