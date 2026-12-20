using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using Mono.Cecil;
using Newtonsoft.Json.Linq;

namespace ModernTarkov
{
    internal static class PluginMaintenance
    {
        private static readonly Version Current = new Version(VersionProtocol.Current);
        private const int MaxBytes = 16 * 1024 * 1024;
        private const string DefaultGitHubRepository = "TheXeler/ModernTarkov";

        internal static void Start(ConfigFile config, ManualLogSource logger, string location)
        {
            var cleanup = config.Bind("Updates", "AutoCleanup", true,
                "Move older copies of this plugin out of plugins on startup. Backups are in BepInEx/ModernTarkovBackups.").Value;
            var update = config.Bind("Updates", "AutoUpdate", false,
                "Download a newer client DLL from a stable GitHub release for this EFT build.").Value;
            var repo = config.Bind("Updates", "GitHubRepository", DefaultGitHubRepository,
                "Trusted public GitHub repository in owner/repo format. Leave blank to use the official repository. Its releases can install executable code.").Value.Trim();
            if (repo.Length == 0) repo = DefaultGitHubRepository;
            if (!cleanup && !update) return;
            new Thread(() =>
            {
                if (cleanup)
                {
                    try { Cleanup(location, logger); }
                    catch (Exception error) { logger.LogWarning($"Plugin cleanup skipped: {error.Message}"); }
                }
                if (!update) return;
                try { CheckRelease(repo, Path.GetDirectoryName(location), logger); }
                catch (Exception error) { logger.LogWarning($"Update skipped: {error.Message}"); }
            }) { IsBackground = true, Name = "ModernTarkov maintenance" }.Start();
        }

        private static IEnumerable<string> Candidates(string root)
        {
            var cache = TypeLoader.LoadAssemblyCache<PluginInfo>("chainloader");
            if (cache != null && cache.Count > 0)
                return cache.Where(entry => entry.Value.CacheItems.Any(info =>
                    info.Metadata.GUID == Plugin.PluginId && info.Metadata.Version < Current)).Select(entry => entry.Key);
            return Scan(root);
        }

        // Only needed when BepInEx's assembly cache is disabled or unavailable.
        private static IEnumerable<string> Scan(string directory)
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.dll")) yield return file;
            foreach (var child in Directory.EnumerateDirectories(directory))
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                    foreach (var file in Scan(child)) yield return file;
        }

        private static void Cleanup(string location, ManualLogSource logger)
        {
            var root = Path.GetFullPath(BepInEx.Paths.PluginPath);
            var backup = Path.Combine(BepInEx.Paths.BepInExRootPath, "ModernTarkovBackups");
            foreach (var path in Candidates(root))
            {
                try
                {
                    if (ArchiveOlder(root, location, path, backup)) logger.LogInfo($"Archived older plugin: {path}");
                }
                catch (BadImageFormatException) { }
                catch (Exception error) { logger.LogWarning($"Cleanup skipped {path}: {error.Message}"); }
            }
        }

        private static bool ArchiveOlder(string root, string location, string path, string backup)
        {
            path = Path.GetFullPath(path);
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(path) ||
                path.Equals(Path.GetFullPath(location), StringComparison.OrdinalIgnoreCase)) return false;
            for (var p = path; !string.Equals(p, root, StringComparison.OrdinalIgnoreCase); p = Path.GetDirectoryName(p))
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) return false;
            var version = ReadVersion(path);
            if (version == null || version >= Current) return false;
            Directory.CreateDirectory(backup);
            if ((File.GetAttributes(backup) & FileAttributes.ReparsePoint) != 0) return false;
            File.Move(path, Path.Combine(backup, $"ModernTarkov.{version}.{Guid.NewGuid():N}.dll.bak"));
            return true;
        }

        // Read metadata without loading the candidate assembly into Mono.
        private static Version ReadVersion(string file)
        {
            using var module = ModuleDefinition.ReadModule(file);
            var plugins = module.GetTypes().SelectMany(t => t.CustomAttributes
                .Where(a => a.AttributeType.FullName == typeof(BepInPlugin).FullName).Select(a => (Type: t, Attribute: a))).Take(2).ToArray();
            if (plugins.Length != 1 || plugins[0].Type.IsAbstract ||
                plugins[0].Type.BaseType?.FullName != "BepInEx.BaseUnityPlugin") return null;
            var args = plugins[0].Attribute.ConstructorArguments;
            return args.Count == 3 && args[0].Value as string == Plugin.PluginId &&
                Version.TryParse(args[2].Value as string, out var version) ? version : null;
        }

        private static void CheckRelease(string repo, string directory, ManualLogSource logger)
        {
            if (!Regex.IsMatch(repo, @"\A[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9_-][A-Za-z0-9_.-]*\z"))
                throw new InvalidOperationException("Set [Updates] GitHubRepository to a trusted owner/repo.");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MaxBytes };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ModernTarkov/" + Current);
            var endpoint = $"https://api.github.com/repos/{repo}/releases";
            const int pageSize = 100;
            var version = Current;
            JToken asset = null;
            for (var page = 1; ; page++)
            {
                var releases = JArray.Parse(http.GetStringAsync($"{endpoint}?per_page={pageSize}&page={page}")
                    .GetAwaiter().GetResult());
                asset = SelectAsset(releases, ref version) ?? asset;
                if (releases.Count < pageSize) break;
            }
            if (asset == null) { logger.LogInfo($"No newer stable client for EFT build {Current.Major}."); return; }
            var target = Path.Combine(directory, $"ModernTarkov.{version}.dll");
            if (File.Exists(target)) { logger.LogWarning($"Update destination already exists: {target}"); return; }
            var id = (long)asset["id"];
            var size = (long)asset["size"];
            if (id <= 0 || size <= 0 || size > MaxBytes) throw new InvalidDataException("Invalid release asset.");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/octet-stream");
            var bytes = http.GetByteArrayAsync($"{endpoint}/assets/{id}").GetAwaiter().GetResult();
            if (bytes.Length != size) throw new InvalidDataException("Incomplete download.");
            Stage(target, version, bytes, (string)asset["digest"]);
            logger.LogInfo($"Downloaded ModernTarkov {version}. Restart the game to load it.");
        }

        private static JToken SelectAsset(JArray releases, ref Version version)
        {
            JToken selected = null;
            foreach (var release in releases)
            {
                if ((bool?)release["draft"] != false || (bool?)release["prerelease"] != false ||
                    !(release["assets"] is JArray assets)) continue;
                foreach (var asset in assets)
                {
                    var match = Regex.Match((string)asset["name"] ?? "", @"\AModernTarkov\.([0-9]+\.[0-9]+\.[0-9]+)\.dll\z");
                    if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var next) ||
                        next.Major != version.Major || next <= version || (string)asset["state"] != "uploaded") continue;
                    selected = asset;
                    version = next;
                }
            }
            return selected;
        }

        private static void Stage(string target, Version version, byte[] bytes, string digest)
        {
            using var sha = SHA256.Create();
            var actual = "sha256:" + BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Missing or incorrect GitHub SHA-256 digest.");
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                if (ReadVersion(temp) != version) throw new InvalidDataException("Plugin GUID or version mismatch.");
                File.Move(temp, target);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
