using System.Diagnostics;
using System.Text;
using Ditto.Core.Models;

namespace Ditto.Core.Services;

public static class RuntimeLaunchBuilder
{
    public const string GameExecutableName = "game_scarlett_master.exe";

    public static RuntimeKind DetectRuntimeKind(string? runtimeExePath)
    {
        if (string.IsNullOrWhiteSpace(runtimeExePath)) return RuntimeKind.Unknown;
        var name = Path.GetFileName(runtimeExePath).ToLowerInvariant();
        if (name.Contains("ditto", StringComparison.Ordinal) || name.Contains("hustler", StringComparison.Ordinal)) return RuntimeKind.Ditto;
        if (name.Contains("vodka", StringComparison.Ordinal)) return RuntimeKind.Vodka;
        return RuntimeKind.Unknown;
    }

    public static string GetRuntimeRoot(string runtimeExePath)
    {
        var dir = Path.GetDirectoryName(runtimeExePath) ?? Environment.CurrentDirectory;
        var dirName = Path.GetFileName(dir);
        if (string.Equals(dirName, "bin", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent)) return parent;
        }
        return dir;
    }

    public static ProcessStartInfo BuildPlayStartInfo(
        LauncherConfig config,
        IReadOnlyDictionary<string, string> settingsValues)
    {
        var kind = DetectRuntimeKind(config.Paths.RuntimeExe);
        var runtimeRoot = GetRuntimeRoot(config.Paths.RuntimeExe);
        var psi = new ProcessStartInfo
        {
            FileName = config.Paths.RuntimeExe,
            WorkingDirectory = runtimeRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // Strip inherited LARP_* variables so previous shell sessions cannot override launcher settings.
        var existingLarpKeys = psi.Environment.Keys
            .Where(k => k.StartsWith("LARP_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var key in existingLarpKeys)
        {
            psi.Environment.Remove(key);
        }

        if (kind == RuntimeKind.Vodka)
        {
            var gameExe = Path.Combine(config.Paths.GameDir, GameExecutableName);
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add(gameExe);
            psi.ArgumentList.Add("--execute");
            psi.ArgumentList.Add("--console");
            psi.ArgumentList.Add(NormalizeConsole(config.Launch.ConsoleProfile));
            if (config.Launch.SkipIntro)
            {
                psi.ArgumentList.Add("-skipToIIS");
            }
            AddVodkaRuntimeFolders(psi, runtimeRoot);
        }
        else
        {
            if (config.Launch.SkipIntro)
            {
                psi.ArgumentList.Add("-skipToIIS");
            }
        }

        ApplyCommonEnvironment(psi, config, settingsValues, kind);
        return psi;
    }

    public static ProcessStartInfo BuildCompileStartInfo(LauncherConfig config)
    {
        var kind = DetectRuntimeKind(config.Paths.RuntimeExe);
        var runtimeRoot = GetRuntimeRoot(config.Paths.RuntimeExe);
        var psi = new ProcessStartInfo
        {
            FileName = config.Paths.RuntimeExe,
            WorkingDirectory = runtimeRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var existingLarpKeys = psi.Environment.Keys
            .Where(k => k.StartsWith("LARP_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var key in existingLarpKeys)
        {
            psi.Environment.Remove(key);
        }

        psi.Environment["LARP_GAME_DIR"] = config.Paths.GameDir;
        psi.Environment["LARP_DATA_DIR"] = config.Paths.DataDir;
        psi.Environment["LARP_CACHE_DIR"] = config.Paths.CacheDir;
        psi.Environment["LARP_CONSOLE"] = NormalizeConsole(config.Launch.ConsoleProfile);
        psi.Environment["LARP_DSTORAGE_CACHE_GB"] = Math.Max(0, config.Launch.DStorageCacheGb).ToString();

        if (kind == RuntimeKind.Vodka)
        {
            psi.ArgumentList.Add("prepare-shaders");
            psi.ArgumentList.Add(config.Paths.GameDir);
            psi.ArgumentList.Add("--prepare-mode");
            psi.ArgumentList.Add(NormalizePrepareMode(config.Launch.PrepareMode));
            psi.ArgumentList.Add("--console");
            psi.ArgumentList.Add(NormalizeConsole(config.Launch.ConsoleProfile));
        }
        else
        {
            var threads = Math.Clamp(config.Launch.CompileThreads, 1, Math.Max(1, Environment.ProcessorCount));
            psi.Environment["LARP_NO_MODS"] = "1";
            psi.Environment["LARP_DISPLAY_MODE"] = "borderless";
            psi.Environment["LARP_FRAME_RATE"] = "60";
            psi.Environment["LARP_PC_RENDER_COMPILE"] = threads.ToString();
        }

        foreach (var (k, v) in config.CustomEnvVars)
        {
            if (!string.IsNullOrWhiteSpace(k))
            {
                psi.Environment[k.Trim()] = v;
            }
        }

        return psi;
    }

    public static string FormatCommandPreview(ProcessStartInfo psi)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in psi.Environment
            .Where(kv => kv.Key.StartsWith("LARP_", StringComparison.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"$env:{k} = \"{v}\"");
        }
        sb.Append($"& \"{psi.FileName}\"");
        foreach (var arg in psi.ArgumentList)
        {
            var escaped = arg.Contains(' ') ? $"\"{arg}\"" : arg;
            sb.Append(' ').Append(escaped);
        }
        return sb.ToString();
    }

    public static string GetLogDirectory(LauncherConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.Paths.RuntimeExe))
        {
            return Path.Combine(GetRuntimeRoot(config.Paths.RuntimeExe), "logs");
        }
        return Path.Combine(LauncherConfigStore.GetConfigDirectory(), "logs");
    }

    private static void ApplyCommonEnvironment(
        ProcessStartInfo psi,
        LauncherConfig config,
        IReadOnlyDictionary<string, string> settings,
        RuntimeKind kind)
    {
        psi.Environment["LARP_GAME_DIR"] = config.Paths.GameDir;
        psi.Environment["LARP_DATA_DIR"] = config.Paths.DataDir;
        psi.Environment["LARP_CACHE_DIR"] = config.Paths.CacheDir;
        psi.Environment["LARP_CONSOLE"] = NormalizeConsole(config.Launch.ConsoleProfile);
        psi.Environment["LARP_NO_MODS"] = config.Launch.DisableNativeMods ? "1" : "0";
        psi.Environment["LARP_DSTORAGE_CACHE_GB"] = Math.Max(0, config.Launch.DStorageCacheGb).ToString();

        if (!string.IsNullOrWhiteSpace(config.Paths.ExtraModsDir))
        {
            psi.Environment["LARP_MODS_DIR"] = config.Paths.ExtraModsDir;
        }

        if (settings.TryGetValue("display_mode", out var mode) && !IsDefault(mode))
        {
            psi.Environment["LARP_DISPLAY_MODE"] = mode;
        }
        else
        {
            psi.Environment["LARP_DISPLAY_MODE"] = "borderless";
        }

        if (settings.TryGetValue("frame_rate", out var fps) && !IsDefault(fps))
        {
            psi.Environment["LARP_FRAME_RATE"] = fps;
        }

        if (settings.TryGetValue("resolution", out var res) && !IsDefault(res))
        {
            psi.Environment["LARP_RESOLUTION"] = res;
        }

        if (config.Launch.ParachuteGuard)
        {
            psi.Environment["LARP_PARACHUTE_GUARD"] = "1";
        }

        if (config.Launch.StreamBudgetMb is > 0)
        {
            psi.Environment["LARP_STREAM_BUDGET_MB"] = config.Launch.StreamBudgetMb.Value.ToString();
        }

        if (config.Launch.SubrenderWorkers is > 0)
        {
            psi.Environment["LARP_SUBRENDER_WORKERS"] = config.Launch.SubrenderWorkers.Value.ToString();
        }

        if (config.Launch.Ultrawide && (!settings.TryGetValue("resolution", out var r) || IsDefault(r)))
        {
            psi.Environment["LARP_ULTRAWIDE"] = "1";
        }

        if (config.Launch.NoLetterbox)
        {
            psi.Environment["LARP_CUTSCENE_BARS"] = "0";
            psi.Environment["LARP_NO_LETTERBOX"] = "1";
        }

        psi.Environment["LARP_RESHADE"] = config.Launch.EnableReShade ? "1" : "0";
        psi.Environment["LARP_DS_HAPTICS"] = config.Launch.DualSenseHaptics ? "1" : "0";
        psi.Environment["LARP_DS_TRIGGERS"] = config.Launch.DualSenseTriggers ? "1" : "0";
        psi.Environment["LARP_DS_SPEAKER"] = NormalizeSpeaker(config.Launch.DualSenseSpeaker);
        psi.Environment["LARP_DS_SPEAKER_VOLUME"] = Math.Clamp(config.Launch.DualSenseSpeakerVolume, 10, 100).ToString();

        if (!string.IsNullOrWhiteSpace(config.Launch.DualSenseInput) &&
            !string.Equals(config.Launch.DualSenseInput, "auto", StringComparison.OrdinalIgnoreCase))
        {
            psi.Environment["LARP_DUALSENSE"] = config.Launch.DualSenseInput.Trim().ToLowerInvariant();
        }

        if (kind == RuntimeKind.Vodka)
        {
            psi.Environment["LARP_RAIN_FIX"] = config.Launch.RainFix ? "1" : "0";
            if (config.Launch.LazyPipelines) psi.Environment["LARP_LAZY_PIPELINES"] = "1";
            if (config.Launch.GpuCrashDiagnostics)
            {
                psi.Environment["LARP_D3D12_DRED"] = "full";
            }
            if (!string.IsNullOrWhiteSpace(config.Launch.GameDisplay) && config.Launch.GameDisplay != "last")
            {
                psi.Environment["LARP_DISPLAY"] = config.Launch.GameDisplay;
            }
        }

        foreach (var (k, v) in config.CustomEnvVars)
        {
            if (!string.IsNullOrWhiteSpace(k))
            {
                psi.Environment[k.Trim()] = v;
            }
        }
    }

    private static void AddVodkaRuntimeFolders(ProcessStartInfo psi, string runtimeRoot)
    {
        var dlss = Path.Combine(runtimeRoot, "dlss");
        var sl = Path.Combine(runtimeRoot, "streamline");
        var fsr = Path.Combine(runtimeRoot, "fsr");
        var mfg = Path.Combine(runtimeRoot, "mfg", "MFGUnlocker.dll");
        if (Directory.Exists(dlss)) psi.Environment["LARP_DLSS_PATH"] = dlss;
        if (Directory.Exists(sl)) psi.Environment["LARP_STREAMLINE_DIR"] = sl;
        if (Directory.Exists(fsr)) psi.Environment["LARP_FSR_PATH"] = fsr;
        if (File.Exists(mfg)) psi.Environment["LARP_MFG_UNLOCKER"] = mfg;
    }

    private static string NormalizeSpeaker(string? value) => (value ?? "both").Trim().ToLowerInvariant() switch
    {
        "off" or "0" or "main" => "off",
        "pad" or "controller" => "pad",
        _ => "both"
    };

    private static string NormalizeConsole(string? value) =>
        string.Equals(value, "series-s", StringComparison.OrdinalIgnoreCase) ? "series-s" : "series-x";

    private static string NormalizePrepareMode(string? value) => (value ?? "full").ToLowerInvariant() switch
    {
        "fast" => "fast",
        "balanced" => "balanced",
        _ => "full"
    };

    private static bool IsDefault(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value, "default", StringComparison.OrdinalIgnoreCase);
}
