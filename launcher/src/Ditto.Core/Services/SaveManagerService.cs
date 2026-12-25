using Ditto.Core.Models;

namespace Ditto.Core.Services;

public static class SaveManagerService
{
    public const string TitleId = "7952987A";

    public static string GetSavesDirectory(string dataDir) =>
        Path.Combine(dataDir, TitleId, "saves");

    public static string GetTitleDataDirectory(string dataDir) =>
        Path.Combine(dataDir, TitleId);

    public static string? GetLinkTarget(string path)
    {
        if (!Directory.Exists(path)) return null;
        var info = new DirectoryInfo(path);
        return info.LinkTarget;
    }

    public static IReadOnlyList<SaveFileEntry> ListSaves(string dataDir)
    {
        var savesDir = GetSavesDirectory(dataDir);
        if (!Directory.Exists(savesDir)) return [];

        return new DirectoryInfo(savesDir)
            .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new SaveFileEntry(f.Name, f.FullName, f.Length, f.LastWriteTime))
            .ToList();
    }

    public static IReadOnlyList<SaveBackupEntry> ListBackups(string dataDir)
    {
        var titleDir = GetTitleDataDirectory(dataDir);
        if (!Directory.Exists(titleDir)) return [];

        var backups = new List<SaveBackupEntry>();
        foreach (var dir in new DirectoryInfo(titleDir).EnumerateDirectories("saves-backup-*"))
        {
            var files = dir.EnumerateFiles("*", SearchOption.AllDirectories).ToList();
            var bytes = files.Sum(f => f.Length);
            backups.Add(new SaveBackupEntry(dir.Name, dir.FullName, files.Count, bytes, dir.CreationTime));
        }

        return backups.OrderByDescending(b => b.CreatedAt).ToList();
    }

    public static SaveBackupEntry CreateBackup(string dataDir, string prefix = "saves-backup-ditto")
    {
        var savesDir = GetSavesDirectory(dataDir);
        if (!Directory.Exists(savesDir))
        {
            throw new DirectoryNotFoundException($"Saves directory not found: {savesDir}");
        }

        var titleDir = GetTitleDataDirectory(dataDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var targetDir = Path.Combine(titleDir, $"{prefix}-{stamp}");
        var suffix = 1;
        while (Directory.Exists(targetDir))
        {
            targetDir = Path.Combine(titleDir, $"{prefix}-{stamp}-{suffix++}");
        }

        CopyDirectory(savesDir, targetDir);
        var files = new DirectoryInfo(targetDir).EnumerateFiles("*", SearchOption.AllDirectories).ToList();
        return new SaveBackupEntry(
            Path.GetFileName(targetDir),
            targetDir,
            files.Count,
            files.Sum(f => f.Length),
            DateTimeOffset.Now);
    }

    public static SaveBackupEntry RestoreBackup(string dataDir, string backupPath)
    {
        if (!Directory.Exists(backupPath))
        {
            throw new DirectoryNotFoundException($"Backup directory not found: {backupPath}");
        }

        var savesDir = GetSavesDirectory(dataDir);
        Directory.CreateDirectory(savesDir);

        // Always snapshot the current saves before overwriting them.
        var safetyBackup = CreateBackup(dataDir, "saves-backup-pre-restore");

        foreach (var file in Directory.EnumerateFiles(savesDir, "*", SearchOption.TopDirectoryOnly))
        {
            File.Delete(file);
        }
        CopyDirectory(backupPath, savesDir);
        return safetyBackup;
    }

    public static void ImportIntoEmptySaves(string sourceSavesDir, string targetDataDir)
    {
        if (!Directory.Exists(sourceSavesDir))
        {
            throw new DirectoryNotFoundException($"Source saves folder not found: {sourceSavesDir}");
        }

        var targetSavesDir = GetSavesDirectory(targetDataDir);
        if (Directory.Exists(targetSavesDir) && Directory.EnumerateFileSystemEntries(targetSavesDir).Any())
        {
            throw new InvalidOperationException("Target saves folder is not empty. Use a backup or switch folder instead.");
        }

        Directory.CreateDirectory(targetSavesDir);
        CopyDirectory(sourceSavesDir, targetSavesDir);
    }

    public static IReadOnlyList<DiscoveredSaveFolder> DiscoverSiblingSaveFolders(LauncherConfig config)
    {
        var results = new List<DiscoveredSaveFolder>();
        var candidates = new List<(string Label, string Path)>();

        string? parent = null;
        if (!string.IsNullOrWhiteSpace(config.Paths.RuntimeExe))
        {
            parent = Path.GetDirectoryName(RuntimeLaunchBuilder.GetRuntimeRoot(config.Paths.RuntimeExe));
        }
        else if (!string.IsNullOrWhiteSpace(config.Paths.GameDir))
        {
            parent = Path.GetDirectoryName(config.Paths.GameDir);
        }

        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
        {
            candidates.Add(("Shared saves", Path.Combine(parent, "shared-saves", "saves")));
            candidates.Add(("Ditto data", Path.Combine(parent, "ditto-data", "data", TitleId, "saves")));
            candidates.Add(("Hustler data", Path.Combine(parent, "hustler-data", "data", TitleId, "saves")));
            candidates.Add(("VODKA", Path.Combine(parent, "vodka-win64", "data", TitleId, "saves")));
            candidates.Add(("LMB", Path.Combine(parent, "larp-more-better", "data", TitleId, "saves")));
        }

        var localLarp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "larp", "data", TitleId, "saves");
        candidates.Add(("LocalAppData larp", localLarp));

        foreach (var (label, path) in candidates)
        {
            if (!Directory.Exists(path)) continue;
            var files = new DirectoryInfo(path).EnumerateFiles("*", SearchOption.TopDirectoryOnly).ToList();
            var latest = files.Count > 0 ? files.Max(f => (DateTimeOffset?)f.LastWriteTime) : null;
            results.Add(new DiscoveredSaveFolder(label, path, files.Count, latest));
        }

        return results;
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var dest = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, dest, overwrite: true);
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            var destSub = Path.Combine(destinationDir, Path.GetFileName(sub));
            CopyDirectory(sub, destSub);
        }
    }
}
