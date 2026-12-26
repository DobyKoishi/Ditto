using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ditto.Core.Models;

namespace Ditto.Core.Services;

public sealed class AchievementProgressEntry
{
    [JsonPropertyName("percent")]
    public int Percent { get; set; }

    [JsonPropertyName("unlocked_at")]
    public long? UnlockedAt { get; set; }

    [JsonPropertyName("imported")]
    public bool Imported { get; set; }
}

public sealed class AchievementStoreFile
{
    [JsonPropertyName("schema")]
    public int Schema { get; set; } = 1;

    [JsonPropertyName("title_id")]
    public string TitleId { get; set; } = SaveManagerService.TitleId;

    [JsonPropertyName("seeded_quiet_import")]
    public bool SeededQuietImport { get; set; }

    [JsonPropertyName("entries")]
    public Dictionary<string, AchievementProgressEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record AchievementRow(
    AchievementCatalogEntry Meta,
    int Percent,
    long? UnlockedAt,
    bool Imported)
{
    public bool IsUnlocked => Percent >= 100;
}

public sealed record SaveSyncInfo(int SlotCount, string? LatestSlotName, DateTime? LatestSaveUtc);

public sealed record AchievementSnapshot(
    IReadOnlyList<AchievementRow> Rows,
    int UnlockedCount,
    int TotalBaseCount,
    int GamerscoreEarned,
    int GamerscoreTotal,
    SaveSyncInfo SaveInfo,
    bool PlatinumUnlocked);

public sealed record AchievementSyncResult(
    int SourcesScanned,
    int ImportedNew,
    int Upgraded,
    SaveSyncInfo SaveInfo);

/// <summary>
/// LMB-compatible offline achievements store (achievements.json + achievements.txt)
/// with monotonic external import, save-slot progress detection, and timestamped backup reset.
/// </summary>
public static class AchievementService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string GetStorePath(string dataDir) =>
        Path.Combine(dataDir, SaveManagerService.TitleId, "achievements.json");

    public static string GetTxtMirrorPath(string dataDir) =>
        Path.Combine(dataDir, SaveManagerService.TitleId, "achievements.txt");

    public static AchievementStoreFile LoadStore(string dataDir)
    {
        var store = new AchievementStoreFile();
        var jsonPath = GetStorePath(dataDir);
        if (File.Exists(jsonPath))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<AchievementStoreFile>(File.ReadAllText(jsonPath, new UTF8Encoding(false)));
                if (parsed is not null)
                {
                    store.Schema = parsed.Schema > 0 ? parsed.Schema : 1;
                    store.TitleId = string.IsNullOrWhiteSpace(parsed.TitleId) ? SaveManagerService.TitleId : parsed.TitleId;
                    store.SeededQuietImport = parsed.SeededQuietImport;
                    if (parsed.Entries is not null)
                    {
                        foreach (var (k, v) in parsed.Entries)
                        {
                            if (int.TryParse(k, out var id) && id is > 0 and <= 4096)
                            {
                                MergeEntry(store, id, v.Percent, v.UnlockedAt, v.Imported);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Keep empty/txt-merged store on corrupt JSON.
            }
        }

        var txtPath = GetTxtMirrorPath(dataDir);
        if (File.Exists(txtPath))
        {
            try
            {
                foreach (var (id, pct) in ParseTxtProgress(File.ReadAllText(txtPath, new UTF8Encoding(false))))
                {
                    MergeEntry(store, id, pct, null, true);
                }
            }
            catch { }
        }

        MaybeAwardPlatinum(store);
        return store;
    }

    public static void SaveStore(string dataDir, AchievementStoreFile store)
    {
        MaybeAwardPlatinum(store);
        var dir = Path.Combine(dataDir, SaveManagerService.TitleId);
        Directory.CreateDirectory(dir);

        var jsonPath = GetStorePath(dataDir);
        var tmpJson = jsonPath + ".tmp";
        File.WriteAllText(tmpJson, JsonSerializer.Serialize(store, JsonOpts), new UTF8Encoding(false));
        File.Move(tmpJson, jsonPath, overwrite: true);

        var sb = new StringBuilder();
        foreach (var (key, entry) in store.Entries.OrderBy(p => int.TryParse(p.Key, out var n) ? n : int.MaxValue))
        {
            sb.Append(key).Append('\t').Append(Math.Clamp(entry.Percent, 0, 100)).AppendLine();
        }
        var txtPath = GetTxtMirrorPath(dataDir);
        var tmpTxt = txtPath + ".tmp";
        File.WriteAllText(tmpTxt, sb.ToString(), new UTF8Encoding(false));
        File.Move(tmpTxt, txtPath, overwrite: true);
    }

    public static AchievementSnapshot BuildSnapshot(string dataDir, string? savesDir = null)
    {
        var store = LoadStore(dataDir);
        var rows = new List<AchievementRow>(AchievementCatalog.All.Count);
        var unlockedBase = 0;
        var score = 0;
        var platinum = false;

        foreach (var meta in AchievementCatalog.All)
        {
            var found = store.Entries.TryGetValue(meta.Id.ToString(), out var e);
            var pct = found && e is not null ? Math.Clamp(e.Percent, 0, 100) : 0;
            var ts = found ? e?.UnlockedAt : null;
            var imported = found && e?.Imported == true;
            rows.Add(new AchievementRow(meta, pct, ts, imported));

            if (pct >= 100)
            {
                if (meta.Id == AchievementCatalog.PlatinumId)
                {
                    platinum = true;
                }
                else
                {
                    unlockedBase++;
                    score += meta.Gamerscore;
                }
            }
        }

        var saveInfo = InspectSaves(savesDir ?? SaveManagerService.GetSavesDirectory(dataDir));
        return new AchievementSnapshot(
            rows,
            unlockedBase,
            AchievementCatalog.BaseCount,
            Math.Min(score, AchievementCatalog.TotalGamerscore),
            AchievementCatalog.TotalGamerscore,
            saveInfo,
            platinum);
    }

    public static AchievementSyncResult SyncFromExternalAndSaves(
        string dataDir,
        string? savesDir = null,
        string? baseRoot = null)
    {
        var store = LoadStore(dataDir);
        var ownJson = Path.GetFullPath(GetStorePath(dataDir));
        var ownTxt = Path.GetFullPath(GetTxtMirrorPath(dataDir));

        var candidates = CollectExternalSources(baseRoot);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ownJson, ownTxt };
        var scanned = 0;
        var added = 0;
        var upgraded = 0;

        foreach (var path in candidates)
        {
            string full;
            try { full = Path.GetFullPath(path); } catch { continue; }
            if (!File.Exists(full) || !seen.Add(full)) continue;
            scanned++;

            try
            {
                var content = File.ReadAllText(full, new UTF8Encoding(false));
                var pairs = full.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? ParseExternalJson(content)
                    : ParseTxtProgress(content).Select(p => (p.Id, p.Percent, (long?)null)).ToList();

                foreach (var (id, pct, ts) in pairs)
                {
                    var key = id.ToString();
                    var existed = store.Entries.ContainsKey(key);
                    var changed = MergeEntry(store, id, pct, ts, imported: true);
                    if (changed)
                    {
                        if (existed) upgraded++;
                        else added++;
                    }
                }
            }
            catch { }
        }

        var hadAny = store.Entries.Count > 0;
        if (added > 0 || upgraded > 0 || (hadAny && !File.Exists(ownJson)))
        {
            store.SeededQuietImport = true;
            SaveStore(dataDir, store);
        }

        var saveInfo = InspectSaves(savesDir ?? SaveManagerService.GetSavesDirectory(dataDir));
        return new AchievementSyncResult(scanned, added, upgraded, saveInfo);
    }

    public static string? ResetWithBackup(string dataDir)
    {
        var jsonPath = GetStorePath(dataDir);
        string? backupPath = null;
        if (File.Exists(jsonPath))
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            backupPath = Path.Combine(dataDir, SaveManagerService.TitleId, $"achievements-backup-{stamp}.json");
            File.Copy(jsonPath, backupPath, overwrite: true);
        }

        var fresh = new AchievementStoreFile { TitleId = SaveManagerService.TitleId, SeededQuietImport = false };
        SaveStore(dataDir, fresh);
        return backupPath;
    }

    public static SaveSyncInfo InspectSaves(string? savesDir)
    {
        if (string.IsNullOrWhiteSpace(savesDir) || !Directory.Exists(savesDir))
        {
            return new SaveSyncInfo(0, null, null);
        }

        try
        {
            var slotCount = 0;
            string? latestName = null;
            DateTime? latestTime = null;

            foreach (var dir in Directory.EnumerateDirectories(savesDir, "SARC*", SearchOption.AllDirectories))
            {
                slotCount++;
                var name = Path.GetFileName(dir).Split('~')[0];
                var dt = Directory.GetLastWriteTimeUtc(dir);
                if (latestTime is null || dt > latestTime)
                {
                    latestTime = dt;
                    latestName = name;
                }
            }

            return new SaveSyncInfo(slotCount, latestName, latestTime);
        }
        catch
        {
            return new SaveSyncInfo(0, null, null);
        }
    }

    private static bool MergeEntry(AchievementStoreFile store, int id, int percent, long? unlockedAt, bool imported)
    {
        if (id is <= 0 or > 4096) return false;
        var pct = Math.Clamp(percent, 0, 100);
        var key = id.ToString();
        if (!store.Entries.TryGetValue(key, out var existing))
        {
            store.Entries[key] = new AchievementProgressEntry
            {
                Percent = pct,
                UnlockedAt = pct >= 100 ? unlockedAt : null,
                Imported = imported
            };
            return true;
        }

        var changed = false;
        if (pct > existing.Percent)
        {
            existing.Percent = pct;
            changed = true;
        }
        if (existing.Percent >= 100 && existing.UnlockedAt is null && unlockedAt is not null)
        {
            existing.UnlockedAt = unlockedAt;
            changed = true;
        }
        if (pct >= 100 && !imported && existing.Imported)
        {
            existing.Imported = false;
            changed = true;
        }
        return changed;
    }

    private static void MaybeAwardPlatinum(AchievementStoreFile store)
    {
        var platKey = AchievementCatalog.PlatinumId.ToString();
        if (store.Entries.TryGetValue(platKey, out var existing) && existing.Percent >= 100) return;

        var allDone = true;
        long? newest = null;
        var allImported = true;
        for (var id = 1; id <= AchievementCatalog.BaseCount; id++)
        {
            if (!store.Entries.TryGetValue(id.ToString(), out var e) || e.Percent < 100)
            {
                allDone = false;
                break;
            }
            if (!e.Imported) allImported = false;
            if (e.UnlockedAt is { } ts && (newest is null || ts > newest)) newest = ts;
        }

        if (!allDone) return;
        store.Entries[platKey] = new AchievementProgressEntry
        {
            Percent = 100,
            UnlockedAt = allImported ? newest : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Imported = allImported
        };
    }

    private static IReadOnlyList<string> CollectExternalSources(string? baseRoot)
    {
        var outList = new List<string>();
        var roots = new List<string>();
        void AddRoot(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p) && !roots.Contains(p, StringComparer.OrdinalIgnoreCase))
            {
                roots.Add(p);
            }
        }

        if (!string.IsNullOrWhiteSpace(baseRoot))
        {
            AddRoot(baseRoot);
        }
        else
        {
            var cur = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 10 && cur is not null; i++)
            {
                AddRoot(cur.FullName);
                cur = cur.Parent;
            }
            AddRoot(Environment.CurrentDirectory);
        }

        string[] siblingDirs = ["larp-more-better", "vodka-win64", "hustler-data"];
        foreach (var root in roots)
        {
            foreach (var sub in siblingDirs)
            {
                foreach (var fname in new[] { "achievements.json", "achievements.txt" })
                {
                    var cand = Path.Combine(root, sub, "data", SaveManagerService.TitleId, fname);
                    if (File.Exists(cand)) outList.Add(cand);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(baseRoot))
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
            {
                foreach (var sub in new[] { "larp", "larp-more-better", "LarpMoreBetter", "GTA VI Achievements Enhanced", "ViceTrack", "Meritline" })
                {
                    foreach (var fname in new[] { "achievements.json", "achievements.txt" })
                    {
                        var c1 = Path.Combine(local, sub, "data", SaveManagerService.TitleId, fname);
                        if (File.Exists(c1)) outList.Add(c1);
                        var c2 = Path.Combine(local, sub, fname);
                        if (File.Exists(c2)) outList.Add(c2);
                    }
                }
            }
        }

        return outList;
    }

    public static List<(int Id, int Percent)> ParseTxtProgress(string text)
    {
        var list = new List<(int, int)>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimStart('\uFEFF').Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (int.TryParse(parts[0], out var id) && int.TryParse(parts[1], out var pct) && id is > 0 and <= 4096)
            {
                list.Add((id, Math.Clamp(pct, 0, 100)));
            }
        }
        return list;
    }

    private static List<(int Id, int Percent, long? UnlockedAt)> ParseExternalJson(string text)
    {
        var list = new List<(int, int, long?)>();
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in entries.EnumerateObject())
            {
                if (!int.TryParse(prop.Name, out var id) || id is <= 0 or > 4096) continue;
                var pct = prop.Value.TryGetProperty("percent", out var pEl) && pEl.TryGetInt32(out var pv) ? Math.Clamp(pv, 0, 100) : 0;
                long? ts = prop.Value.TryGetProperty("unlocked_at", out var tEl) && tEl.TryGetInt64(out var tv) ? tv : null;
                list.Add((id, pct, ts));
            }
        }
        return list;
    }
}
