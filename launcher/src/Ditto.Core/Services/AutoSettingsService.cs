using Ditto.Core.Models;

namespace Ditto.Core.Services;

public sealed record AutoSettingsRecommendation(
    string PresetId,
    string ConsoleProfile,
    IReadOnlyDictionary<string, string> PictureOverrides,
    IReadOnlyDictionary<string, string> UntestedOverrides,
    bool EnableUltrawide,
    string RecommendedResolution,
    string RecommendedUpscaler,
    string RecommendedUpscalerMode,
    string RecommendedFrameGen,
    string RecommendedFrameGenerator,
    string HardwareTier);

public static class AutoSettingsService
{
    public static AutoSettingsRecommendation Recommend(SystemSnapshot snapshot, string? runtimeRoot = null)
    {
        var gpu = snapshot.GpuName ?? string.Empty;
        var vram = snapshot.GpuVramGb > 0 ? snapshot.GpuVramGb : 8.0;
        var ram = snapshot.TotalRamGb > 0 ? snapshot.TotalRamGb : 16.0;

        var isNvidia = gpu.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || gpu.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || gpu.Contains("RTX", StringComparison.OrdinalIgnoreCase)
            || gpu.Contains("GTX", StringComparison.OrdinalIgnoreCase);
        var isIntel = gpu.Contains("Intel", StringComparison.OrdinalIgnoreCase)
            || gpu.Contains("Arc", StringComparison.OrdinalIgnoreCase);
        var isRtx50 = isNvidia && gpu.Contains("RTX 50", StringComparison.OrdinalIgnoreCase);
        var isRtx40 = isNvidia && gpu.Contains("RTX 40", StringComparison.OrdinalIgnoreCase);
        var isRtx30 = isNvidia && gpu.Contains("RTX 30", StringComparison.OrdinalIgnoreCase);
        var isRtx20 = isNvidia && gpu.Contains("RTX 20", StringComparison.OrdinalIgnoreCase);
        var isRtx = isRtx50 || isRtx40 || isRtx30 || isRtx20;

        var hasDlssd = HasAnyFile(runtimeRoot,
            ["dlss\\nvngx_dlssd.dll", "bin\\dlss\\nvngx_dlssd.dll", "nvngx_dlssd.dll", "bin\\nvngx_dlssd.dll"]);
        var hasXessFg = (HasAnyFile(runtimeRoot, ["xess\\libxess_fg.dll", "bin\\xess\\libxess_fg.dll", "libxess_fg.dll"])
            && HasAnyFile(runtimeRoot, ["xess\\libxell.dll", "bin\\xess\\libxell.dll", "libxell.dll"]));

        // If runtimeRoot is omitted (e.g. unit tests without disk layout), assume bundled optional libs follow GPU tier.
        var assumeDlssd = string.IsNullOrWhiteSpace(runtimeRoot) || hasDlssd;

        string presetId;
        string consoleProfile;
        string textureDetail;
        string rayReconstruction;
        string rawReflections;
        string fullReflections;
        string tier;

        // 16 GB PCs typically report 15.7-15.9 GB usable physical RAM.
        if (vram < 8.5 || ram < 14.5)
        {
            presetId = PresetCatalog.SeriesSId;
            consoleProfile = "series-s";
            textureDetail = vram < 7.0 ? "2 levels down" : "1 level down";
            rayReconstruction = "off";
            rawReflections = "off";
            fullReflections = "off";
            tier = "entry";
        }
        else if (vram < 11.5)
        {
            presetId = PresetCatalog.SeriesXId;
            consoleProfile = "series-x";
            textureDetail = "1 level down";
            rayReconstruction = isRtx && assumeDlssd ? "on" : "off";
            rawReflections = "off";
            fullReflections = "off";
            tier = "mid";
        }
        else if (vram < 15.5)
        {
            presetId = PresetCatalog.SeriesXAdvancedId;
            consoleProfile = "series-x";
            textureDetail = "full";
            rayReconstruction = isRtx && assumeDlssd ? "on" : "off";
            rawReflections = isRtx && assumeDlssd ? "on" : "off";
            fullReflections = "on";
            tier = "high";
        }
        else
        {
            presetId = PresetCatalog.Ps5ProId;
            consoleProfile = "series-x";
            textureDetail = "full";
            rayReconstruction = isRtx && assumeDlssd ? "on" : "off";
            rawReflections = isRtx && assumeDlssd ? "on" : "off";
            fullReflections = "on";
            tier = "ultra";
        }

        var primary = snapshot.Monitors.FirstOrDefault(m => m.IsPrimary) ?? snapshot.Monitors.FirstOrDefault();
        var monW = primary?.Width ?? 2560;
        var monH = primary?.Height ?? 1440;
        var enableUltrawide = (long)monW * 9 > (long)monH * 17;

        var resolution = PickResolution(monW, monH, vram < 8.5);
        var is4K = resolution is "3840x2400" or "3840x2160" or "3840x1600" or "5120x2160" or "5120x1440";

        var upscaler = isRtx ? "dlss" : "fsr";
        var upscalerMode = is4K && vram < 15.5 ? "balanced" : "quality";

        string frameGen;
        string frameGenerator;
        string reflex;
        if (isRtx40 || isRtx50)
        {
            frameGen = "2x";
            frameGenerator = "dlss";
            reflex = "on";
        }
        else if (hasXessFg && (isIntel || !isNvidia || isRtx30 || isRtx20))
        {
            frameGen = "2x";
            frameGenerator = "xess";
            reflex = isNvidia ? "on" : "off";
        }
        else
        {
            frameGen = "off";
            frameGenerator = isIntel ? "xess" : "dlss";
            reflex = isNvidia ? "on" : "off";
        }

        var picture = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["resolution"] = resolution,
            ["upscaler"] = upscaler,
            ["upscaler_mode"] = upscalerMode,
            ["texture_detail"] = textureDetail,
            ["ray_reconstruction"] = rayReconstruction,
            ["raw_reflections"] = rawReflections,
            ["full_reflections"] = fullReflections,
            ["frame_generation"] = frameGen,
            ["frame_generator"] = frameGenerator,
            ["reflex"] = reflex,
            ["frame_rate"] = "60",
            ["taa"] = "0"
        };

        var untested = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        return new AutoSettingsRecommendation(
            presetId,
            consoleProfile,
            picture,
            untested,
            enableUltrawide,
            resolution,
            upscaler,
            upscalerMode,
            frameGen,
            frameGenerator,
            tier);
    }

    private static string PickResolution(int width, int height, bool capTo1080p)
    {
        if (capTo1080p)
        {
            return (long)width * 9 > (long)height * 17 ? "2560x1080" : "1920x1080";
        }

        var exact = $"{width}x{height}";
        if (SettingCatalog.ResolutionChoices.Contains(exact, StringComparer.OrdinalIgnoreCase))
        {
            return exact;
        }

        var targetArea = (double)width * height;
        var targetAspect = width / Math.Max(1.0, height);
        string best = "2560x1440";
        double bestScore = double.MaxValue;

        foreach (var choice in SettingCatalog.ResolutionChoices)
        {
            if (choice == "default") continue;
            var parts = choice.Split('x');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var cw) || !int.TryParse(parts[1], out var ch)) continue;
            var aspectDiff = Math.Abs((cw / Math.Max(1.0, ch)) - targetAspect);
            var areaDiff = Math.Abs(Math.Log(((double)cw * ch) / Math.Max(1.0, targetArea)));
            var score = aspectDiff * 4.0 + areaDiff;
            if (score < bestScore)
            {
                bestScore = score;
                best = choice;
            }
        }

        return best;
    }

    private static bool HasAnyFile(string? root, string[] relativePaths)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        foreach (var rel in relativePaths)
        {
            if (File.Exists(Path.Combine(root, rel))) return true;
        }
        return false;
    }
}
