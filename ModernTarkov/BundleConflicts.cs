using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace ModernTarkov
{
    internal enum BundleConflictMode { Off, Detect, Repair }

    internal static class BundleConflicts
    {
        private sealed class Record
        {
            public long Size, Utc;
            public string Cab, SourceHash, CopyHash, CopyId;
        }

        private static string Hex(byte[] hash) => BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();

        private static string Hash(Stream file)
        {
            using var sha = SHA256.Create();
            file.Position = 0;
            return Hex(sha.ComputeHash(file));
        }

        private static void Publish(string temp, string target)
        {
            if (File.Exists(target)) File.Replace(temp, target, null);
            else File.Move(temp, target);
        }

        internal static Dictionary<string, string> Scan(string root, Dictionary<string, string> paths,
            HashSet<string> dependencies, BundleConflictMode mode, Action<string> log)
        {
            var redirects = new Dictionary<string, string>();
            if (mode == BundleConflictMode.Off) return redirects;
            Directory.CreateDirectory(root);
            string index = Path.Combine(root, "index-v1.json");
            Dictionary<string, Record> old = null;
            try
            {
                if (File.Exists(index)) old = JsonConvert.DeserializeObject<Dictionary<string, Record>>(File.ReadAllText(index));
            }
            catch (Exception ex) { log("Ignoring CAB index: " + ex.Message); }

            var previous = old?.Values.Where(r => r?.CopyId != null).Select(r => r.CopyId).ToArray();
            var records = new Dictionary<string, Record>();
            int reused = 0, skipped = 0, groups = 0, built = 0;
            foreach (var path in paths.Values.Distinct())
            {
                try
                {
                    var info = new FileInfo(path);
                    if (old != null && old.TryGetValue(path, out var cached) && cached != null &&
                        info.Length == cached.Size && info.LastWriteTimeUtc.Ticks == cached.Utc)
                    {
                        records[path] = cached;
                        reused++;
                        continue;
                    }
                    using var file = info.OpenRead();
                    records[path] = new Record { Size = info.Length, Utc = info.LastWriteTimeUtc.Ticks,
                        Cab = new UnityBundle(file).Cab };
                }
                catch (NotSupportedException) { skipped++; }
                catch (Exception ex) { skipped++; log($"CAB scan skipped {path}: {ex.Message}"); }
            }

            var candidates = paths.Where(p => records.TryGetValue(p.Value, out var r) && r.Cab != null);
            foreach (var group in candidates.GroupBy(p => records[p.Value].Cab).Where(g => g.Count() > 1))
            {
                groups++;
                var members = group.OrderByDescending(p => dependencies.Contains(p.Key))
                    .ThenBy(p => p.Key, StringComparer.Ordinal).ToArray();
                log($"Duplicate {group.Key}: {string.Join(", ", members.Select(p => p.Key))}");
                if (mode != BundleConflictMode.Repair) continue;

                string originalHash = null;
                foreach (var member in members)
                {
                    try
                    {
                        using var file = File.OpenRead(member.Value);
                        var record = records[member.Value];
                        string hash = Hash(file);
                        if (member.Key == members[0].Key) { originalHash = hash; continue; }
                        if (originalHash == hash)
                        {
                            log($"Identical copy of {members[0].Key}, unchanged: {member.Key}");
                            continue;
                        }
                        if (dependencies.Contains(member.Key))
                        {
                            log($"Leaving shared dependency unchanged: {member.Key}");
                            continue;
                        }

                        using var sha = SHA256.Create();
                        string id = Hex(sha.ComputeHash(Encoding.UTF8.GetBytes("v1/" + member.Key + "/" + hash))).Substring(0, 32);
                        string target = Path.Combine(root, id + ".bundle");
                        if (record.SourceHash == hash && record.CopyId == id && File.Exists(target))
                        {
                            using var cached = File.OpenRead(target);
                            if (Hash(cached) == record.CopyHash)
                            {
                                redirects[member.Key] = target;
                                continue;
                            }
                        }

                        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            var source = new UnityBundle(file);
                            if (source.Cab != group.Key) throw new InvalidDataException("CAB changed during scan");
                            using (var copy = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite))
                            {
                                source.Rewrite(file, copy, "CAB-" + id);
                                if (new UnityBundle(copy).Cab != "CAB-" + id) throw new InvalidDataException("CAB verification failed");
                                record.CopyHash = Hash(copy);
                            }
                            Publish(temp, target);
                            record.CopyId = id;
                            record.SourceHash = hash;
                            redirects[member.Key] = target;
                            built++;
                        }
                        finally { if (File.Exists(temp)) File.Delete(temp); }
                    }
                    catch (Exception ex) { log($"Keeping original {member.Key}: {ex.Message}"); }
                }
            }
            // Only retire files created by a previous repair pass in this cache.
            if (mode == BundleConflictMode.Repair && previous != null)
            {
                var active = new HashSet<string>(redirects.Values, StringComparer.OrdinalIgnoreCase);
                foreach (var id in previous)
                {
                    if (id.Length != 32 || !id.All(Uri.IsHexDigit)) continue;
                    var path = Path.Combine(root, id + ".bundle");
                    if (active.Contains(path)) continue;
                    try { File.Delete(path); }
                    catch (Exception ex) { log($"Cannot retire {path}: {ex.Message}"); }
                }
            }
            string staging = index + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staging, JsonConvert.SerializeObject(records));
                Publish(staging, index);
            }
            catch (Exception ex) { log("Cannot save CAB index: " + ex.Message); }
            finally { if (File.Exists(staging)) File.Delete(staging); }
            log($"CAB {mode}: {records.Count} scanned, {reused} indexed hits, {skipped} skipped, " +
                $"{groups} duplicate groups, {built} generated, {redirects.Count} redirected.");
            return redirects;
        }
    }
}
