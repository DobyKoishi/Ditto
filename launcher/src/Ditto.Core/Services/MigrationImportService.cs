using System.Text;
using Ditto.Core.Models;

namespace Ditto.Core.Services;

public enum MigrationSourceKind
{
    Unknown,
    Vodka,
    Lmb
}

public sealed record MigrationSourceSummary(
    MigrationSourceKind Kind,
    string Label,
    string SourceDir,
    string? GameDir,
    string? SettingsFilePath,
    string? SavesDir,
    int SaveFileCount,
    string? BindingsPath,
    string? ConsoleProfile,
    string? DisplaySummary);

public sealed record MigrationImportOptions(
    bool CopySettings = true,
    bool CopySaves = true,
    bool CopyBindings = true,
    bool ApplyGameDir = true);

public sealed record MigrationImportResult(
    bool ImportedSettings,
    int ImportedSavesCount,
    bool ImportedBindings,
    bool AppliedGameDir,
    string TargetDataDir,
    string TargetSettingsPath,
    string TargetSavesDir,
    string? TargetBindingsPath,
    string? BackupDir,
    string? GameDir);

public sealed record ExistingDittoState(
    bool HasExistingConfig,
    bool HasGameAndRuntime,
    bool HasCompiledCache,
    long PipelineCacheFiles,
    long ShaderCacheFiles,
    int SaveFileCount,
    string? ActivePresetName,
    string? GameDir,
    bool HasRenderPack = false);

/// <summary>
/// Discovers sibling VODKA / LMB installs and copies settings, saves, and bindings
/// into Ditto's own standalone data directory without remapping or mutating source folders.
/// </summary>
public static class MigrationImportService
{
    public const string TitleId = SaveManagerService.TitleId;

    public static ExistingDittoState DetectExistingDittoState(LauncherConfig config, SystemSnapshot? snapshot = null)
    {
        var hasRuntime = !string.IsNullOrWhiteSpace(config.Paths.RuntimeExe) && File.Exists(config.Paths.RuntimeExe);
        var hasGame = !string.IsNullOrWhiteSpace(config.Paths.GameDir)
            && File.Exists(Path.Combine(config.Paths.GameDir, RuntimeLaunchBuilder.GameExecutableName));
        var settingsPath = string.IsNullOrWhiteSpace(config.Paths.DataDir)
            ? string.Empty
            : SettingsIniStore.GetSettingsPath(config.Paths.DataDir);
        var hasSettings = !string.IsNullOrWhiteSpace(settingsPath) && File.Exists(settingsPath);
        var hasConfigFile = File.Exists(LauncherConfigStore.GetConfigPath());

        var pipeFiles = snapshot?.PipelineCacheFiles
            ?? SystemHealthService.MeasureFolder(Path.Combine(config.Paths.CacheDir ?? string.Empty, "pipelines")).Files;
        var shaderFiles = snapshot?.ShaderCacheFiles
            ?? SystemHealthService.MeasureFolder(Path.Combine(config.Paths.CacheDir ?? string.Empty, "shaders")).Files;
        var savesCount = string.IsNullOrWhiteSpace(config.Paths.DataDir)
            ? 0
            : CountFilesRecursive(SaveManagerService.GetSavesDirectory(config.Paths.DataDir));

        string? presetId = null;
        if (hasSettings)
        {
            try
            {
                var doc = SettingsIniStore.Load(settingsPath);
                presetId = PresetCatalog.DetectMatchingPreset(doc, config.Launch.ConsoleProfile);
            }
            catch { }
        }

        var coreDir = RuntimeLibraryService.ResolveRuntimeBinDirectory(config.Paths.RuntimeExe);
        var hasRenderPack = !string.IsNullOrWhiteSpace(coreDir) && File.Exists(Path.Combine(coreDir, "render.pack"));

        return new ExistingDittoState(
            HasExistingConfig: (hasConfigFile || hasSettings) && hasRuntime && hasGame,
            HasGameAndRuntime: hasRuntime && hasGame,
            HasCompiledCache: (pipeFiles + shaderFiles) > 0,
            PipelineCacheFiles: pipeFiles,
            ShaderCacheFiles: shaderFiles,
            SaveFileCount: savesCount,
            ActivePresetName: presetId,
            GameDir: hasGame ? config.Paths.GameDir : null,
            HasRenderPack: hasRenderPack);
    }

    public static IReadOnlyList<MigrationSourceSummary> DetectSiblingSources(string? baseRoot = null)
    {
        var roots = new List<string>();
        void AddRoot(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p) &&
                !roots.Contains(p, StringComparer.OrdinalIgnoreCase))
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
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 10 && dir is not null; i++)
            {
                AddRoot(dir.FullName);
                dir = dir.Parent;
            }
            AddRoot(Environment.CurrentDirectory);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<MigrationSourceSummary>();
        string[] candidateNames = ["vodka-win64", "larp-more-better"];

        foreach (var root in roots)
        {
            foreach (var name in candidateNames)
            {
                var candidate = Path.Combine(root, name);
                if (!Directory.Exists(candidate)) continue;
                var full = Path.GetFullPath(candidate);
                if (!seen.Add(full)) continue;
                var summary = ScanSourceFolder(full);
                if (summary is not null && summary.Kind != MigrationSourceKind.Unknown)
                {
                    results.Add(summary);
                }
            }
        }

        return results;
    }

    public static MigrationSourceSummary? ScanSourceFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return null;
        var fullDir = Path.GetFullPath(folderPath);

        var lmbToml = Path.Combine(fullDir, "lmb.toml");
        if (File.Exists(lmbToml))
        {
            return ScanLmbFolder(fullDir, lmbToml);
        }

        var vodkaExe = Path.Combine(fullDir, "vodka.exe");
        var settingsIni = Path.Combine(fullDir, "data", TitleId, "settings.ini");
        if (File.Exists(vodkaExe) || File.Exists(settingsIni))
        {
            return ScanVodkaFolder(fullDir, settingsIni);
        }

        // Generic folder containing 7952987A data layout
        var directSettings = Path.Combine(fullDir, TitleId, "settings.ini");
        var directSaves = Path.Combine(fullDir, TitleId, "saves");
        if (File.Exists(directSettings) || Directory.Exists(directSaves))
        {
            var savesDir = Directory.Exists(directSaves) ? directSaves : null;
            var saveCount = CountFilesRecursive(savesDir);
            var bindings = Path.Combine(fullDir, "bindings.ini");
            return new MigrationSourceSummary(
                MigrationSourceKind.Vodka,
                Path.GetFileName(fullDir),
                fullDir,
                FindSiblingGameDir(fullDir),
                File.Exists(directSettings) ? directSettings : null,
                savesDir,
                saveCount,
                File.Exists(bindings) ? bindings : null,
                null,
                null);
        }

        return null;
    }

    public static MigrationImportResult ImportCopyIntoDitto(
        MigrationSourceSummary source,
        string targetDataDir,
        string? targetBindingsPath = null,
        MigrationImportOptions? options = null)
    {
        options ??= new MigrationImportOptions();
        Directory.CreateDirectory(targetDataDir);

        var titleDir = Path.Combine(targetDataDir, TitleId);
        Directory.CreateDirectory(titleDir);
        var targetSettingsPath = SettingsIniStore.GetSettingsPath(targetDataDir);
        var targetSavesDir = SaveManagerService.GetSavesDirectory(targetDataDir);

        var importedSettings = false;
        if (options.CopySettings && !string.IsNullOrWhiteSpace(source.SettingsFilePath) && File.Exists(source.SettingsFilePath))
        {
            if (source.Kind == MigrationSourceKind.Lmb &&
                source.SettingsFilePath.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
            {
                var doc = ConvertLmbTomlToSettingsIni(File.ReadAllText(source.SettingsFilePath, new UTF8Encoding(false)));
                SettingsIniStore.Save(targetSettingsPath, doc, createInitialBackup: true);
                importedSettings = true;
            }
            else
            {
                var doc = SettingsIniStore.Load(source.SettingsFilePath);
                SettingsIniStore.Save(targetSettingsPath, doc, createInitialBackup: true);
                importedSettings = true;
            }
        }

        string? backupDir = null;
        var importedSavesCount = 0;
        if (options.CopySaves && !string.IsNullOrWhiteSpace(source.SavesDir) && Directory.Exists(source.SavesDir))
        {
            var resolvedSource = ResolvePhysicalDirectory(source.SavesDir);
            var targetExists = Directory.Exists(targetSavesDir);
            var resolvedTarget = targetExists ? ResolvePhysicalDirectory(targetSavesDir) : Path.GetFullPath(targetSavesDir);

            // Never delete or overwrite if target is a link pointing to the exact same folder.
            if (!string.Equals(resolvedSource, resolvedTarget, StringComparison.OrdinalIgnoreCase))
            {
                if (targetExists && Directory.EnumerateFiles(targetSavesDir, "*", SearchOption.AllDirectories).Any())
                {
                    var backup = SaveManagerService.CreateBackup(targetDataDir, "saves-backup-pre-import");
                    backupDir = backup.FullPath;
                }

                // If target is a symlink/junction, replace only the standalone directory copy target cleanly
                // by ensuring we write into a real directory (do NOT mutate the symlink's target).
                if (targetExists && !string.IsNullOrEmpty(new DirectoryInfo(targetSavesDir).LinkTarget))
                {
                    Directory.Delete(targetSavesDir);
                }

                Directory.CreateDirectory(targetSavesDir);
                importedSavesCount = CopyDirectoryRecursive(source.SavesDir, targetSavesDir);
            }
            else
            {
                // Target already resolves to source saves; materialize as a standalone local copy without touching source.
                var staging = Path.Combine(titleDir, $".saves-copy-{Guid.NewGuid():N}");
                try
                {
                    importedSavesCount = CopyDirectoryRecursive(resolvedSource, staging);
                    if (!string.IsNullOrEmpty(new DirectoryInfo(targetSavesDir).LinkTarget))
                    {
                        Directory.Delete(targetSavesDir);
                        Directory.Move(staging, targetSavesDir);
                    }
                    else
                    {
                        Directory.Delete(staging, recursive: true);
                    }
                }
                catch
                {
                    if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                    throw;
                }
            }
        }

        var importedBindings = false;
        if (options.CopyBindings && !string.IsNullOrWhiteSpace(targetBindingsPath))
        {
            var bindDir = Path.GetDirectoryName(targetBindingsPath);
            if (!string.IsNullOrEmpty(bindDir)) Directory.CreateDirectory(bindDir);

            if (source.Kind == MigrationSourceKind.Lmb &&
                !string.IsNullOrWhiteSpace(source.SettingsFilePath) &&
                source.SettingsFilePath.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
            {
                var exported = ExtractLmbBindingsIni(File.ReadAllText(source.SettingsFilePath, new UTF8Encoding(false)));
                if (!string.IsNullOrWhiteSpace(exported))
                {
                    File.WriteAllText(targetBindingsPath, exported, new UTF8Encoding(false));
                    importedBindings = true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(source.BindingsPath) && File.Exists(source.BindingsPath))
            {
                var resolvedSrc = Path.GetFullPath(source.BindingsPath);
                var resolvedDst = Path.GetFullPath(targetBindingsPath);
                if (!string.Equals(resolvedSrc, resolvedDst, StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(resolvedSrc, resolvedDst, overwrite: true);
                    importedBindings = true;
                }
            }
        }

        var appliedGameDir = options.ApplyGameDir &&
            !string.IsNullOrWhiteSpace(source.GameDir) &&
            Directory.Exists(source.GameDir);

        return new MigrationImportResult(
            importedSettings,
            importedSavesCount,
            importedBindings,
            appliedGameDir,
            targetDataDir,
            targetSettingsPath,
            targetSavesDir,
            targetBindingsPath,
            backupDir,
            appliedGameDir ? source.GameDir : null);
    }

    public static SettingsIniDocument ConvertLmbTomlToSettingsIni(string tomlText)
    {
        var sections = ParseTomlSections(tomlText);
        var doc = SettingsIniDocument.CreateDefault();

        string? GetVal(string section, string key) =>
            sections.TryGetValue(section, out var map) && map.TryGetValue(key, out var v) ? v : null;

        void CopyMapped(string section, string tomlKey, string iniKey, SettingSection targetSection, Func<string, string>? mapFn = null)
        {
            var raw = GetVal(section, tomlKey);
            if (string.IsNullOrWhiteSpace(raw)) return;
            var mapped = mapFn is null ? raw : mapFn(raw);
            if (!string.IsNullOrWhiteSpace(mapped))
            {
                doc.Set(iniKey, mapped, targetSection);
            }
        }

        static string BoolToOnOff(string v) =>
            string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) ? "on"
            : string.Equals(v, "false", StringComparison.OrdinalIgnoreCase) ? "off"
            : v;

        CopyMapped("display", "resolution", "resolution", SettingSection.Picture);
        CopyMapped("display", "frame_rate", "frame_rate", SettingSection.Picture);
        CopyMapped("display", "hdr", "hdr", SettingSection.Picture, BoolToOnOff);

        CopyMapped("graphics", "upscaler", "upscaler", SettingSection.Picture);
        CopyMapped("graphics", "upscaler_mode", "upscaler_mode", SettingSection.Picture);
        CopyMapped("graphics", "dlss_preset", "dlss_preset", SettingSection.Picture, v => v.ToUpperInvariant());
        CopyMapped("graphics", "sharpen_mode", "upscaler_sharpener", SettingSection.Picture);
        CopyMapped("graphics", "sharpening", "upscaler_sharpening", SettingSection.Picture);
        CopyMapped("graphics", "taa", "taa", SettingSection.Picture);
        CopyMapped("graphics", "fg_multiplier", "frame_generation", SettingSection.Picture);
        CopyMapped("graphics", "fg_backend", "frame_generator", SettingSection.Picture, v =>
            v.Contains("dlss", StringComparison.OrdinalIgnoreCase) ? "dlss"
            : v.Contains("fsr", StringComparison.OrdinalIgnoreCase) ? "fsr"
            : v.Contains("xess", StringComparison.OrdinalIgnoreCase) ? "xess"
            : v);
        CopyMapped("graphics", "latency_mode", "reflex", SettingSection.Picture, v =>
            v.Contains("reflex", StringComparison.OrdinalIgnoreCase) ? "on" : v);
        CopyMapped("graphics", "ray_reconstruction", "ray_reconstruction", SettingSection.Picture, BoolToOnOff);
        CopyMapped("graphics", "rr_preset", "rr_preset", SettingSection.Picture, v => v.ToUpperInvariant());
        CopyMapped("graphics", "rr_raw", "raw_reflections", SettingSection.Picture, BoolToOnOff);
        CopyMapped("graphics", "reflection_quality", "reflection_quality", SettingSection.Untested);
        CopyMapped("graphics", "directional_shadow_quality", "directional_shadow_quality", SettingSection.Untested);
        CopyMapped("graphics", "local_shadow_quality", "local_shadow_quality", SettingSection.Untested);
        CopyMapped("graphics", "volumetrics_quality", "volumetrics_quality", SettingSection.Untested);
        CopyMapped("graphics", "water_quality", "water_quality", SettingSection.Untested);
        CopyMapped("graphics", "texture_detail", "texture_detail", SettingSection.Picture);
        CopyMapped("graphics", "tree_tessellation", "tree_tessellation", SettingSection.Untested, BoolToOnOff);
        CopyMapped("controls", "first_person", "first_person", SettingSection.Picture, BoolToOnOff);

        if (sections.TryGetValue("raw_block", out var rawBlock))
        {
            foreach (var (k, v) in rawBlock)
            {
                doc.Set(k, BoolToOnOff(v), SettingSection.Untested);
            }
        }

        return doc;
    }

    private static string ExtractLmbBindingsIni(string tomlText)
    {
        var sections = ParseTomlSections(tomlText);
        if (!sections.TryGetValue("controls.bindings", out var map) || map.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# Imported from LMB lmb.toml by Ditto.");
        foreach (var (k, v) in map)
        {
            sb.Append(k).Append(" = ").AppendLine(v);
        }
        return sb.ToString();
    }

    private static MigrationSourceSummary ScanLmbFolder(string fullDir, string lmbToml)
    {
        var sections = ParseTomlSections(File.ReadAllText(lmbToml, new UTF8Encoding(false)));
        string? Get(string sec, string key) =>
            sections.TryGetValue(sec, out var m) && m.TryGetValue(key, out var v) ? v : null;

        var gameDir = Get("meta", "game_dir");
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            gameDir = FindSiblingGameDir(fullDir);
        }

        var console = Get("meta", "console");
        var res = Get("display", "resolution");
        var upscaler = Get("graphics", "upscaler");
        var mode = Get("graphics", "upscaler_mode");
        var summary = string.Join(" · ", new[] { res, upscaler?.ToUpperInvariant(), mode }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var savesDir = Path.Combine(fullDir, "data", TitleId, "saves");
        if (!Directory.Exists(savesDir)) savesDir = null!;
        var hasBindings = sections.TryGetValue("controls.bindings", out var b) && b.Count > 0;

        return new MigrationSourceSummary(
            MigrationSourceKind.Lmb,
            "LMB",
            fullDir,
            gameDir,
            lmbToml,
            savesDir,
            CountFilesRecursive(savesDir),
            hasBindings ? lmbToml : null,
            console,
            string.IsNullOrWhiteSpace(summary) ? null : summary);
    }

    private static MigrationSourceSummary ScanVodkaFolder(string fullDir, string settingsIni)
    {
        string? displaySummary = null;
        string? settingsPath = File.Exists(settingsIni) ? settingsIni : null;
        if (settingsPath is not null)
        {
            var doc = SettingsIniStore.Load(settingsPath);
            var res = doc.Get("resolution");
            var upscaler = doc.Get("upscaler");
            var mode = doc.Get("upscaler_mode");
            var s = string.Join(" · ", new[] { res, upscaler?.ToUpperInvariant(), mode }.Where(x => !string.IsNullOrWhiteSpace(x)));
            displaySummary = string.IsNullOrWhiteSpace(s) ? null : s;
        }

        var savesDir = Path.Combine(fullDir, "data", TitleId, "saves");
        if (!Directory.Exists(savesDir)) savesDir = null!;
        var bindingsPath = Path.Combine(fullDir, "bindings.ini");

        return new MigrationSourceSummary(
            MigrationSourceKind.Vodka,
            "VODKA",
            fullDir,
            FindSiblingGameDir(fullDir),
            settingsPath,
            savesDir,
            CountFilesRecursive(savesDir),
            File.Exists(bindingsPath) ? bindingsPath : null,
            null,
            displaySummary);
    }

    private static string? FindSiblingGameDir(string folderDir)
    {
        var gameDirTxt = Path.Combine(folderDir, "game-dir.txt");
        if (File.Exists(gameDirTxt))
        {
            var candidate = File.ReadAllText(gameDirTxt).Trim().Trim('"');
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, RuntimeLaunchBuilder.GameExecutableName)))
            {
                return candidate;
            }
        }

        var parent = Path.GetDirectoryName(folderDir);
        if (!string.IsNullOrEmpty(parent))
        {
            var found = FindGameDirectory(parent, maxDepth: 2);
            if (found is not null) return found;
        }

        return null;
    }

    private static string? FindGameDirectory(string root, int maxDepth)
    {
        if (File.Exists(Path.Combine(root, RuntimeLaunchBuilder.GameExecutableName)))
        {
            return root;
        }
        if (maxDepth <= 0) return null;
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(root))
            {
                var match = FindGameDirectory(sub, maxDepth - 1);
                if (match is not null) return match;
            }
        }
        catch { }
        return null;
    }

    private static Dictionary<string, Dictionary<string, string>> ParseTomlSections(string text)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var current = string.Empty;
        sections[current] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
            {
                current = line[1..^1].Trim();
                if (!sections.ContainsKey(current))
                {
                    sections[current] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = UnquoteTomlValue(line[(eq + 1)..].Trim());
            sections[current][key] = value;
        }

        return sections;
    }

    private static string UnquoteTomlValue(string val)
    {
        if (val.Length >= 2 && val[0] == '"' && val[^1] == '"')
        {
            return val[1..^1].Replace("\\\\", "\\").Replace("\\\"", "\"");
        }
        return val;
    }

    private static int CountFilesRecursive(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;
        return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count();
    }

    private static string ResolvePhysicalDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
        return Path.GetFullPath(resolved?.FullName ?? info.FullName).TrimEnd(Path.DirectorySeparatorChar);
    }

    private static int CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
            count++;
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            count += CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
        }
        return count;
    }
}
