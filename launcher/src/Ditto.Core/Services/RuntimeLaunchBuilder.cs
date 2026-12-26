using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Ditto.Core.Models;

namespace Ditto.Core.Services;

public static class RuntimeLaunchBuilder
{
    public const string GameExecutableName = "game_scarlett_master.exe";
    public const ulong ModernRenderPackMinPrograms = 35_000;

    public static ulong? ReadRenderPackProgramCount(string packPath)
    {
        if (string.IsNullOrWhiteSpace(packPath) || !File.Exists(packPath)) return null;
        try
        {
            using var fs = File.OpenRead(packPath);
            if (fs.Length < 16) return null;
            Span<byte> header = stackalloc byte[16];
            var read = fs.Read(header);
            if (read < 16) return null;
            if (!header[..8].SequenceEqual("HUSTLER2"u8)) return null;
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(header[8..16]);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsLegacyRenderPack(string packPath)
    {
        var count = ReadRenderPackProgramCount(packPath);
        return count.HasValue && count.Value < ModernRenderPackMinPrograms;
    }

    public static RuntimeKind DetectRuntimeKind(string? runtimeExePath)
    {
        if (string.IsNullOrWhiteSpace(runtimeExePath)) return RuntimeKind.Unknown;
        var name = Path.GetFileName(runtimeExePath).ToLowerInvariant();
        if (name.Contains("ditto", StringComparison.Ordinal) || name.Contains("hustler", StringComparison.Ordinal)) return RuntimeKind.Ditto;
        return RuntimeKind.Unknown;
    }

    public static string GetRuntimeRoot(string runtimeExePath)
    {
        var dir = Path.GetDirectoryName(runtimeExePath) ?? Environment.CurrentDirectory;
        var dirName = Path.GetFileName(dir);
        if (string.Equals(dirName, "bin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(dirName, "core", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent)) return parent;
        }
        return dir;
    }

    public static string GetBundledCoreDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "core");

    public static string? TryFindCoreBuilderExe(string? runtimeExePath = null)
    {
        if (!string.IsNullOrWhiteSpace(runtimeExePath))
        {
            var dir = Path.GetDirectoryName(runtimeExePath);
            if (!string.IsNullOrEmpty(dir))
            {
                var beside = Path.Combine(dir, "hustler_builder.exe");
                if (File.Exists(beside)) return beside;
            }
        }

        var bundled = Path.Combine(GetBundledCoreDirectory(), "hustler_builder.exe");
        return File.Exists(bundled) ? bundled : null;
    }

    public static string? TryFindPackerExe(string? runtimeExePath = null)
    {
        if (!string.IsNullOrWhiteSpace(runtimeExePath))
        {
            var dir = Path.GetDirectoryName(runtimeExePath);
            if (!string.IsNullOrEmpty(dir))
            {
                var beside = Path.Combine(dir, "ditto_packer.exe");
                if (File.Exists(beside)) return beside;
            }
        }

        var bundled = Path.Combine(GetBundledCoreDirectory(), "ditto_packer.exe");
        return File.Exists(bundled) ? bundled : null;
    }

    public static string? ResolveGpuPackVendorArg(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName)) return null;
        if (gpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            gpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
        {
            return "--amd";
        }
        if (gpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            gpuName.Contains("Arc", StringComparison.OrdinalIgnoreCase))
        {
            return "--other";
        }
        return null;
    }

    public static string ResolveGpuPackVendorTag(string? gpuName) => ResolveGpuPackVendorArg(gpuName) switch
    {
        "--amd" => "amd",
        "--other" => "other",
        _ => "nvidia"
    };

    public static async Task<bool> EnsurePipelinesFileExtractedAsync(string coreDir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(coreDir) || !Directory.Exists(coreDir)) return false;
        var target = Path.Combine(coreDir, "render.pipelines");
        if (File.Exists(target)) return true;

        var gzPath = Path.Combine(coreDir, "render.pipelines.gz");
        if (!File.Exists(gzPath)) return false;

        var tmpPath = target + ".tmp";
        try
        {
            await using (var input = File.OpenRead(gzPath))
            await using (var gz = new GZipStream(input, CompressionMode.Decompress))
            await using (var output = File.Create(tmpPath))
            {
                await gz.CopyToAsync(output, ct);
            }
            File.Move(tmpPath, target, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public static async Task<(bool Success, string Output)> BuildRenderPackAsync(
        string gameDir,
        string targetPackPath,
        string? gpuName,
        int threads,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        var gameExe = Path.Combine(gameDir, GameExecutableName);
        if (!File.Exists(gameExe))
        {
            return (false, $"{GameExecutableName} not found in {gameDir}");
        }

        var targetDir = Path.GetDirectoryName(targetPackPath);
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return (false, "Invalid target render.pack path.");
        }

        var packerExe = TryFindPackerExe(Path.Combine(targetDir, "hustler.exe"));
        if (string.IsNullOrWhiteSpace(packerExe) || !File.Exists(packerExe))
        {
            return (false, "ditto_packer.exe not found.");
        }

        Directory.CreateDirectory(targetDir);
        var psi = new ProcessStartInfo
        {
            FileName = packerExe,
            WorkingDirectory = targetDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add(gameDir);
        psi.ArgumentList.Add(targetPackPath);
        psi.ArgumentList.Add("--threads");
        psi.ArgumentList.Add(Math.Clamp(threads, 1, Math.Max(1, Environment.ProcessorCount)).ToString());
        var vendorArg = ResolveGpuPackVendorArg(gpuName);
        if (vendorArg is not null)
        {
            psi.ArgumentList.Add(vendorArg);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ditto_packer.exe.");
        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
        });

        var tail = new StringBuilder();
        var tailLock = new object();
        void AppendTail(string line)
        {
            lock (tailLock)
            {
                tail.AppendLine(line);
                if (tail.Length > 4000) tail.Remove(0, tail.Length - 3000);
            }
        }

        var stdoutTask = Task.Run(async () =>
        {
            while (await proc.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("PACK_PROGRESS ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && int.TryParse(parts[1], out var done) && int.TryParse(parts[2], out var total))
                    {
                        onProgress?.Invoke(done, total, line);
                        continue;
                    }
                }
                AppendTail(line);
                onProgress?.Invoke(-1, -1, line);
            }
        }, CancellationToken.None);

        var stderrTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync() is { } line)
            {
                AppendTail(line);
                onProgress?.Invoke(-1, -1, line);
            }
        }, CancellationToken.None);

        try
        {
            await proc.WaitForExitAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            await Task.WhenAll(stdoutTask, stderrTask);
            throw;
        }

        string output;
        lock (tailLock) output = tail.ToString().Trim();

        if (proc.ExitCode == 0 && File.Exists(targetPackPath))
        {
            var vendorPath = targetPackPath + ".vendor";
            await File.WriteAllTextAsync(vendorPath, ResolveGpuPackVendorTag(gpuName) + Environment.NewLine, new UTF8Encoding(false), ct);
            return (true, output);
        }

        return (false, string.IsNullOrWhiteSpace(output) ? $"ditto_packer exited with code {proc.ExitCode}." : output);
    }

    public static async Task<(bool Success, string Output)> BuildCoreExecutableAsync(
        string gameDir,
        string targetRuntimeExe,
        CancellationToken ct = default)
    {
        var gameExe = Path.Combine(gameDir, GameExecutableName);
        if (!File.Exists(gameExe))
        {
            return (false, $"{GameExecutableName} not found in {gameDir}");
        }

        var builderExe = TryFindCoreBuilderExe(targetRuntimeExe);
        if (string.IsNullOrWhiteSpace(builderExe) || !File.Exists(builderExe))
        {
            return (false, "hustler_builder.exe not found.");
        }

        var targetDir = Path.GetDirectoryName(targetRuntimeExe);
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return (false, "Invalid target runtime path.");
        }

        Directory.CreateDirectory(targetDir);
        var psi = new ProcessStartInfo
        {
            FileName = builderExe,
            WorkingDirectory = targetDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("pc-program");
        psi.ArgumentList.Add(gameExe);
        psi.ArgumentList.Add(targetRuntimeExe);
        psi.ArgumentList.Add("d137");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start hustler_builder.exe.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var output = (await stdoutTask + "\n" + await stderrTask).Trim();

        if (proc.ExitCode == 0 && File.Exists(targetRuntimeExe))
        {
            var gameDirTxt = Path.Combine(targetDir, "game-dir.txt");
            await File.WriteAllTextAsync(gameDirTxt, gameDir + Environment.NewLine, new UTF8Encoding(false), ct);
            return (true, output);
        }

        return (false, string.IsNullOrWhiteSpace(output) ? $"hustler_builder exited with code {proc.ExitCode}." : output);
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

        if (config.Launch.SkipIntro)
        {
            psi.ArgumentList.Add("-skipToIIS");
        }

        ApplyCommonEnvironment(psi, config, settingsValues, kind);
        return psi;
    }

    public static ProcessStartInfo BuildCompileStartInfo(LauncherConfig config)
        => BuildCompileStartInfo(config, Environment.ProcessorCount);

    public static ProcessStartInfo BuildCompileStartInfo(LauncherConfig config, int processorCount)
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

        var threads = Math.Clamp(config.Launch.CompileThreads, 1, Math.Max(1, processorCount));
        psi.Environment["LARP_NO_MODS"] = "1";
        psi.Environment["LARP_DISPLAY_MODE"] = "borderless";
        psi.Environment["LARP_FRAME_RATE"] = "60";
        psi.Environment["LARP_PC_RENDER_COMPILE"] = threads.ToString();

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

        if (settings.TryGetValue("perf_overlay", out var perfOverlay) && !IsDefault(perfOverlay))
        {
            psi.Environment["LARP_PERF_OVERLAY"] = perfOverlay.Trim().ToLowerInvariant();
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

        if (config.Launch.GpuCrashDiagnostics)
        {
            psi.Environment["LARP_D3D12_DRED"] = "1";
        }

        foreach (var (k, v) in config.CustomEnvVars)
        {
            if (!string.IsNullOrWhiteSpace(k))
            {
                psi.Environment[k.Trim()] = v;
            }
        }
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
