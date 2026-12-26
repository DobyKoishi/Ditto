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
            .EnumerateFiles("*", SearchOption.AllDirectories)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new SaveFileEntry(
                Path.GetRelativePath(savesDir, f.FullName),
                f.FullName,
                f.Length,
                f.LastWriteTime))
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

    public static SaveBackupEntry RestoreBackup(string dataDir, string backupPath) =>
        RestoreBackup(dataDir, backupPath, copyDirectoryOverride: null);

    internal static SaveBackupEntry RestoreBackup(
        string dataDir,
        string backupPath,
        Action<string, string>? copyDirectoryOverride)
    {
        if (!Directory.Exists(backupPath))
        {
            throw new DirectoryNotFoundException($"Backup directory not found: {backupPath}");
        }

        var savesDir = GetSavesDirectory(dataDir);
        if (IsSameOrSubPath(backupPath, savesDir))
        {
            throw new ArgumentException(
                $"Backup directory cannot be the same as or inside the saves directory: {backupPath}",
                nameof(backupPath));
        }

        Directory.CreateDirectory(savesDir);

        // Always snapshot the current saves before overwriting them.
        var safetyBackup = CreateBackup(dataDir, "saves-backup-pre-restore");

        var titleDir = GetTitleDataDirectory(dataDir);
        var stagingDir = Path.Combine(titleDir, $".restore-stage-{Guid.NewGuid():N}");
        var copyDir = copyDirectoryOverride ?? CopyDirectory;

        try
        {
            // Stage the backup first so read/copy errors leave the live saves directory untouched.
            copyDir(backupPath, stagingDir);

            try
            {
                ClearDirectoryContents(savesDir);
                copyDir(stagingDir, savesDir);
            }
            catch (Exception restoreEx)
            {
                try
                {
                    ClearDirectoryContents(savesDir);
                    CopyDirectory(safetyBackup.FullPath, savesDir);
                }
                catch (Exception rollbackEx)
                {
                    throw new AggregateException(
                        "Save restore failed and rollback from pre-restore backup also failed.",
                        restoreEx,
                        rollbackEx);
                }

                throw;
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir))
                {
                    DeleteDirectoryForce(stagingDir);
                }
            }
            catch
            {
                // Best-effort cleanup so staging removal never masks a restore exception.
            }
        }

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
            var files = new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).ToList();
            var latest = files.Count > 0 ? files.Max(f => (DateTimeOffset?)f.LastWriteTime) : null;
            results.Add(new DiscoveredSaveFolder(label, path, files.Count, latest));
        }

        return results;
    }

    private static bool IsSameOrSubPath(string candidatePath, string basePath)
    {
        if (IsSameOrSubPathCore(candidatePath, basePath))
        {
            return true;
        }

        var resolvedCandidate = ResolveFinalPath(candidatePath);
        var resolvedBase = ResolveFinalPath(basePath);
        if (resolvedCandidate is not null && resolvedBase is not null)
        {
            return IsSameOrSubPathCore(resolvedCandidate, resolvedBase);
        }

        return false;
    }

    private static bool IsSameOrSubPathCore(string candidatePath, string basePath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        var normalizedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath));

        if (string.Equals(normalizedCandidate, normalizedBase, comparison))
        {
            return true;
        }

        var prefix = normalizedBase.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedBase
            : normalizedBase + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, comparison);
    }

    private static string? ResolveFinalPath(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return Path.GetFullPath(path);
            }

            var target = Directory.ResolveLinkTarget(path, returnFinalTarget: true);
            return target?.FullName ?? Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private static void ClearDirectoryContents(string dirPath)
    {
        ClearReadOnlyAttribute(dirPath);

        foreach (var file in Directory.EnumerateFiles(dirPath, "*", SearchOption.TopDirectoryOnly))
        {
            ClearReadOnlyAttribute(file);
            File.Delete(file);
        }

        foreach (var subDir in Directory.EnumerateDirectories(dirPath, "*", SearchOption.TopDirectoryOnly))
        {
            DeleteDirectoryForce(subDir);
        }
    }

    private static void DeleteDirectoryForce(string dirPath)
    {
        ClearReadOnlyAttribute(dirPath);

        if ((File.GetAttributes(dirPath) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(dirPath, recursive: false);
            return;
        }

        ClearDirectoryContents(dirPath);
        Directory.Delete(dirPath, recursive: false);
    }

    private static void ClearReadOnlyAttribute(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var dest = Path.Combine(destinationDir, Path.GetFileName(file));
            if (File.Exists(dest))
            {
                ClearReadOnlyAttribute(dest);
            }
            File.Copy(file, dest, overwrite: true);
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            var destSub = Path.Combine(destinationDir, Path.GetFileName(sub));
            CopyDirectory(sub, destSub);
        }
    }
}
