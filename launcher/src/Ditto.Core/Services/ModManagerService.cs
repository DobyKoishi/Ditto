using Ditto.Core.Models;

namespace Ditto.Core.Services;

public static class ModManagerService
{
    private static readonly string[] ModExtensions = [".dll", ".asi", ".luau"];

    public static string GetDefaultModsDirectory(LauncherConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Paths.RuntimeExe)) return string.Empty;
        return Path.Combine(RuntimeLaunchBuilder.GetRuntimeRoot(config.Paths.RuntimeExe), "mods");
    }

    public static IReadOnlyList<ModEntry> ListMods(LauncherConfig config)
    {
        var entries = new List<ModEntry>();
        var folders = new List<string>();

        var defaultDir = GetDefaultModsDirectory(config);
        if (!string.IsNullOrWhiteSpace(defaultDir)) folders.Add(defaultDir);
        if (!string.IsNullOrWhiteSpace(config.Paths.ExtraModsDir) &&
            !folders.Contains(config.Paths.ExtraModsDir, StringComparer.OrdinalIgnoreCase))
        {
            folders.Add(config.Paths.ExtraModsDir);
        }

        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                var name = file.Name;
                var isDisabled = name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                var baseName = isDisabled ? name[..^".disabled".Length] : name;
                var ext = Path.GetExtension(baseName).ToLowerInvariant();
                if (!ModExtensions.Contains(ext)) continue;

                entries.Add(new ModEntry(
                    baseName,
                    file.FullName,
                    folder,
                    ext.TrimStart('.').ToUpperInvariant(),
                    !isDisabled,
                    file.Length));
            }
        }

        return entries.OrderBy(m => m.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static ModEntry SetModEnabled(ModEntry mod, bool enabled)
    {
        if (mod.Enabled == enabled) return mod;

        var dir = Path.GetDirectoryName(mod.FullPath) ?? mod.SourceFolder;
        var targetName = enabled ? mod.FileName : mod.FileName + ".disabled";
        var targetPath = Path.Combine(dir, targetName);

        if (File.Exists(mod.FullPath))
        {
            File.Move(mod.FullPath, targetPath, overwrite: true);
        }

        return mod with { FullPath = targetPath, Enabled = enabled };
    }

    public static void ApplyModProfile(LauncherConfig config, ModProfileData profileData, string profileName)
    {
        if (!profileData.EnabledFilesByProfile.TryGetValue(profileName, out var enabledList))
        {
            enabledList = [];
        }
        var enabledSet = new HashSet<string>(enabledList, StringComparer.OrdinalIgnoreCase);

        foreach (var mod in ListMods(config))
        {
            var shouldEnable = enabledSet.Contains(mod.FileName);
            if (mod.Enabled != shouldEnable)
            {
                SetModEnabled(mod, shouldEnable);
            }
        }
    }

    public static void CaptureActiveModProfile(LauncherConfig config, ModProfileData profileData)
    {
        var enabled = ListMods(config)
            .Where(m => m.Enabled)
            .Select(m => m.FileName)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        profileData.EnabledFilesByProfile[profileData.ActiveProfile] = enabled;
        LauncherConfigStore.SaveModProfiles(profileData);
    }
}
