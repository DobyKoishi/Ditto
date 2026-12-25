using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ditto.Core.Models;

namespace Ditto.Core.Services;

public static class LauncherConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string GetConfigDirectory()
    {
        var exeDir = AppContext.BaseDirectory;
        var portableMarker = Path.Combine(exeDir, "ditto-portable.txt");
        if (File.Exists(portableMarker))
        {
            return exeDir;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ditto");
    }

    public static string GetConfigPath() => Path.Combine(GetConfigDirectory(), "ditto-config.json");
    public static string GetWindowStatePath() => Path.Combine(GetConfigDirectory(), "ditto-window.json");
    public static string GetPlaytimePath() => Path.Combine(GetConfigDirectory(), "playtime.json");
    public static string GetModProfilesPath() => Path.Combine(GetConfigDirectory(), "mod-profiles.json");

    public static LauncherConfig Load()
    {
        var path = GetConfigPath();
        LauncherConfig config;
        if (File.Exists(path))
        {
            try
            {
                var json = File.ReadAllText(path, new UTF8Encoding(false));
                config = JsonSerializer.Deserialize<LauncherConfig>(json, JsonOptions) ?? new LauncherConfig();
            }
            catch
            {
                config = new LauncherConfig();
            }
        }
        else
        {
            config = new LauncherConfig
            {
                Language = DetectDefaultLanguage(),
                OobeCompleted = false
            };
            AutoDiscoverPaths(config);
        }

        if (string.IsNullOrWhiteSpace(config.Paths.RuntimeExe) &&
            string.IsNullOrWhiteSpace(config.Paths.GameDir))
        {
            AutoDiscoverPaths(config);
        }

        return config;
    }

    public static string DetectDefaultLanguage(CultureInfo? culture = null)
    {
        var c = culture ?? CultureInfo.CurrentUICulture;
        var name = c.Name;
        if (string.IsNullOrWhiteSpace(name)) return "en-US";
        if (name.StartsWith("zh-CN", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("zh-SG", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "zh", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN";
        }
        return "en-US";
    }

    public static void Save(LauncherConfig config) => WriteJsonAtomic(GetConfigPath(), config);

    public static WindowStateData LoadWindowState() =>
        ReadJson(GetWindowStatePath(), new WindowStateData());

    public static void SaveWindowState(WindowStateData state) =>
        WriteJsonAtomic(GetWindowStatePath(), state);

    public static PlaytimeData LoadPlaytime() =>
        ReadJson(GetPlaytimePath(), new PlaytimeData());

    public static void SavePlaytime(PlaytimeData data) =>
        WriteJsonAtomic(GetPlaytimePath(), data);

    public static ModProfileData LoadModProfiles() =>
        ReadJson(GetModProfilesPath(), new ModProfileData());

    public static void SaveModProfiles(ModProfileData data) =>
        WriteJsonAtomic(GetModProfilesPath(), data);

    public static void ExportProfileJson(string filePath, SavedSettingsProfile profile) =>
        WriteJsonAtomic(filePath, profile);

    public static SavedSettingsProfile ImportProfileJson(string filePath)
    {
        var json = File.ReadAllText(filePath, new UTF8Encoding(false));
        var profile = JsonSerializer.Deserialize<SavedSettingsProfile>(json, JsonOptions)
            ?? throw new InvalidDataException("Invalid profile JSON.");
        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            profile.Name = Path.GetFileNameWithoutExtension(filePath);
        }
        return profile;
    }

    public static void AutoDiscoverPaths(LauncherConfig config)
    {
        var roots = GetSearchRoots();

        // Check bundled core\ directory first (standalone release layout).
        var bundledCore = RuntimeLaunchBuilder.GetBundledCoreDirectory();
        if (Directory.Exists(bundledCore) &&
            (File.Exists(Path.Combine(bundledCore, "hustler.exe")) ||
             File.Exists(Path.Combine(bundledCore, "hustler_builder.exe")) ||
             File.Exists(Path.Combine(bundledCore, "hustler_game.dll"))))
        {
            config.Paths.RuntimeExe = Path.Combine(bundledCore, "hustler.exe");
            var appRoot = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(config.Paths.DataDir))
            {
                config.Paths.DataDir = Path.Combine(appRoot, "data");
            }
            if (string.IsNullOrWhiteSpace(config.Paths.CacheDir))
            {
                config.Paths.CacheDir = Path.Combine(appRoot, "cache");
            }
            var coreBindings = Path.Combine(bundledCore, "bindings.ini");
            if (string.IsNullOrWhiteSpace(config.Paths.BindingsPath) && File.Exists(coreBindings))
            {
                config.Paths.BindingsPath = coreBindings;
            }
            var gameDirTxt = Path.Combine(bundledCore, "game-dir.txt");
            if (string.IsNullOrWhiteSpace(config.Paths.GameDir) && File.Exists(gameDirTxt))
            {
                var fromTxt = File.ReadAllText(gameDirTxt).Trim().Trim('"');
                if (Directory.Exists(fromTxt)) config.Paths.GameDir = fromTxt;
            }
        }
        else
        {
            // Fallback: discover nearby standalone Ditto / Hustler runtime installs.
            foreach (var root in roots)
            {
                var dittoCoreBinExe = Path.Combine(root, "bin", "ditto-core.exe");
                var dittoCoreExe = Path.Combine(root, "ditto-core.exe");
                var dittoBinExe = Path.Combine(root, "bin", "ditto.exe");
                var hustlerCoreExe = Path.Combine(root, "core", "hustler.exe");
                var hustlerExe = Path.Combine(root, "hustler-by-cointoss", "bin", "hustler.exe");
                var hustlerRootExe = Path.Combine(root, "bin", "hustler.exe");
                var directHustlerExe = Path.Combine(root, "hustler.exe");

                string? foundCore = File.Exists(hustlerCoreExe) ? hustlerCoreExe
                    : File.Exists(dittoCoreBinExe) ? dittoCoreBinExe
                    : File.Exists(dittoCoreExe) ? dittoCoreExe
                    : File.Exists(dittoBinExe) ? dittoBinExe
                    : File.Exists(hustlerExe) ? hustlerExe
                    : File.Exists(hustlerRootExe) ? hustlerRootExe
                    : File.Exists(directHustlerExe) ? directHustlerExe
                    : null;

                if (foundCore is not null)
                {
                    config.Paths.RuntimeExe = foundCore;
                    var runtimeRoot = RuntimeLaunchBuilder.GetRuntimeRoot(foundCore);
                    var gameDirTxt = Path.Combine(runtimeRoot, "game-dir.txt");
                    if (File.Exists(gameDirTxt))
                    {
                        var fromTxt = File.ReadAllText(gameDirTxt).Trim().Trim('"');
                        if (Directory.Exists(fromTxt))
                        {
                            config.Paths.GameDir = fromTxt;
                        }
                    }

                    var siblingData = Path.Combine(Path.GetDirectoryName(runtimeRoot) ?? root, "hustler-data", "data");
                    var siblingCache = Path.Combine(Path.GetDirectoryName(runtimeRoot) ?? root, "hustler-data", "cache");
                    if (Directory.Exists(siblingData))
                    {
                        config.Paths.DataDir = siblingData;
                    }
                    if (Directory.Exists(siblingCache))
                    {
                        config.Paths.CacheDir = siblingCache;
                    }

                    var bindings = Path.Combine(runtimeRoot, "bindings.ini");
                    if (File.Exists(bindings))
                    {
                        config.Paths.BindingsPath = bindings;
                    }
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(config.Paths.GameDir))
        {
            foreach (var root in roots)
            {
                var found = FindGameDirectory(root, maxDepth: 2);
                if (found is not null)
                {
                    config.Paths.GameDir = found;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(config.Paths.DataDir) && !string.IsNullOrWhiteSpace(config.Paths.RuntimeExe))
        {
            config.Paths.DataDir = Path.Combine(RuntimeLaunchBuilder.GetRuntimeRoot(config.Paths.RuntimeExe), "data");
        }
        if (string.IsNullOrWhiteSpace(config.Paths.CacheDir) && !string.IsNullOrWhiteSpace(config.Paths.RuntimeExe))
        {
            config.Paths.CacheDir = Path.Combine(RuntimeLaunchBuilder.GetRuntimeRoot(config.Paths.RuntimeExe), "cache");
        }
        if (string.IsNullOrWhiteSpace(config.Paths.BindingsPath) && !string.IsNullOrWhiteSpace(config.Paths.RuntimeExe))
        {
            config.Paths.BindingsPath = Path.Combine(RuntimeLaunchBuilder.GetRuntimeRoot(config.Paths.RuntimeExe), "bindings.ini");
        }
    }

    private static string? FindGameDirectory(string root, int maxDepth)
    {
        if (File.Exists(Path.Combine(root, "game_scarlett_master.exe")))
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

    private static List<string> GetSearchRoots()
    {
        var roots = new List<string>();
        void AddIfValid(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path) &&
                !roots.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                roots.Add(path);
            }
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir is not null; i++)
        {
            AddIfValid(dir.FullName);
            dir = dir.Parent;
        }
        AddIfValid(Environment.CurrentDirectory);
        return roots;
    }

    private static T ReadJson<T>(string path, T fallback)
    {
        if (!File.Exists(path)) return fallback;
        try
        {
            var json = File.ReadAllText(path, new UTF8Encoding(false));
            return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var tmp = $"{path}.tmp";
        var json = JsonSerializer.Serialize(value, JsonOptions);
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
