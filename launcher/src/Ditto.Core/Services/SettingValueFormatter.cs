using Ditto.Core.Models;

namespace Ditto.Core.Services;

public sealed record SettingChoiceOption(string RawValue, string DisplayText)
{
    public override string ToString() => DisplayText;
}

public static class SettingValueFormatter
{
    private static readonly HashSet<string> SliderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "upscaler_sharpening",
        "neural_rendering_scale",
        "draw_scale",
        "crowd_density",
        "traffic_density",
        "motion_blur_scale",
        "color_filter",
        "directional_screen_space_shadow_quality",
        "decoration_resolution_shift",
        "vehicle_hd_count",
        "gamma",
        "panel_scale",
        "first_person_fov"
    };

    public static readonly string[] AspectRatioChoices = ["all", "16:9", "16:10", "21:9", "32:9"];

    public static bool IsSliderSetting(string settingKey) => SliderKeys.Contains(settingKey);

    public static string GetAspectRatioCategory(string? resolution)
    {
        var lower = (resolution ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(lower) || lower == "default") return "all";
        var parts = lower.Split('x');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var w) || !int.TryParse(parts[1], out var h) || h <= 0)
            return "all";
        var ratio = (double)w / h;
        if (ratio >= 3.2) return "32:9";
        if (ratio >= 2.15) return "21:9";
        if (ratio <= 1.66) return "16:10";
        return "16:9";
    }

    public static string FormatAspectRatio(string ratio, bool isChinese) => (ratio ?? "all").ToLowerInvariant() switch
    {
        "16:9" => isChinese ? "16:9 (标准宽屏)" : "16:9 (Standard)",
        "16:10" => isChinese ? "16:10 (加高 / 笔记本)" : "16:10 (Tall / Laptop)",
        "21:9" => isChinese ? "21:9 / 24:10 (超宽)" : "21:9 / 24:10 (Ultrawide)",
        "32:9" => isChinese ? "32:9 (带鱼屏)" : "32:9 (Super UW)",
        _ => isChinese ? "全部比例" : "All Ratios"
    };

    public static IReadOnlyList<string> FilterResolutionsByAspect(IEnumerable<string> resolutions, string aspectRatio)
    {
        if (string.IsNullOrWhiteSpace(aspectRatio) || string.Equals(aspectRatio, "all", StringComparison.OrdinalIgnoreCase))
        {
            return resolutions.ToList();
        }
        return resolutions
            .Where(r => !string.Equals(r, "default", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(GetAspectRatioCategory(r), aspectRatio, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static string PickClosestResolutionForAspect(string? currentResolution, string targetAspect)
    {
        var candidates = FilterResolutionsByAspect(SettingCatalog.ResolutionChoices, targetAspect);
        if (candidates.Count == 0) return currentResolution ?? "2560x1440";
        if (string.Equals(targetAspect, "all", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(currentResolution) ? "2560x1440" : currentResolution;
        }
        if (!string.IsNullOrWhiteSpace(currentResolution) &&
            candidates.Contains(currentResolution, StringComparer.OrdinalIgnoreCase))
        {
            return currentResolution;
        }

        double targetArea = 2560.0 * 1440.0;
        if (!string.IsNullOrWhiteSpace(currentResolution))
        {
            var p = currentResolution.ToLowerInvariant().Split('x');
            if (p.Length == 2 && int.TryParse(p[0], out var cw) && int.TryParse(p[1], out var ch) && cw > 0 && ch > 0)
            {
                targetArea = (double)cw * ch;
            }
        }

        string best = candidates[0];
        double bestDiff = double.MaxValue;
        foreach (var c in candidates)
        {
            var p = c.Split('x');
            if (p.Length != 2 || !int.TryParse(p[0], out var w) || !int.TryParse(p[1], out var h)) continue;
            var diff = Math.Abs(Math.Log(((double)w * h) / targetArea));
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = c;
            }
        }
        return best;
    }

    public static IReadOnlyList<SettingChoiceOption> BuildChoices(SettingDefinition def, bool isChinese) =>
        def.Choices.Select(c => new SettingChoiceOption(c, FormatValue(def.Key, c, isChinese))).ToList();

    public static string FormatValue(string settingKey, string rawValue, bool isChinese)
    {
        var trimmed = (rawValue ?? string.Empty).Trim();
        var lower = trimmed.ToLowerInvariant();
        var keyLower = settingKey.ToLowerInvariant();

        if (keyLower == "dlss_preset")
        {
            return lower switch
            {
                "m" => isChinese ? "M (推荐 · 2代均衡)" : "M (Rec · Gen-2)",
                "l" => isChinese ? "L (超高性能优化)" : "L (Ultra Perf)",
                "k" => isChinese ? "K (1代 · 锐利)" : "K (Gen-1 Crisp)",
                "j" => isChinese ? "J (1代 · 稳定)" : "J (Gen-1 Stable)",
                "e" => isChinese ? "E (旧版 CNN)" : "E (Legacy CNN)",
                "" or "default" => isChinese ? "自动 (等同 E · CNN)" : "Auto (E · CNN)",
                _ when trimmed.Length == 1 && char.IsLetter(trimmed[0]) =>
                    isChinese ? $"预设 {char.ToUpperInvariant(trimmed[0])} (旧版)" : $"Preset {char.ToUpperInvariant(trimmed[0])} (Legacy)",
                _ => trimmed.ToUpperInvariant()
            };
        }

        if (keyLower == "rr_preset")
        {
            return lower switch
            {
                "" or "default" => isChinese ? "自动 (580+ 用 F，旧用 E)" : "Auto (F 580+, else E)",
                "f" => isChinese ? "F (推荐 · 580+ 驱动)" : "F (Rec · 580+)",
                "e" => isChinese ? "E (兼容 · 旧版过渡)" : "E (Compat · Older)",
                "d" => isChinese ? "D (旧版 · 3.5/4.0)" : "D (Legacy · 3.5/4.0)",
                _ when trimmed.Length == 1 && char.IsLetter(trimmed[0]) =>
                    isChinese ? $"预设 {char.ToUpperInvariant(trimmed[0])}" : $"Preset {char.ToUpperInvariant(trimmed[0])}",
                _ => trimmed.ToUpperInvariant()
            };
        }

        if (keyLower == "resolution")
        {
            if (string.IsNullOrEmpty(lower) || lower == "default")
            {
                return isChinese ? "跟随主机档位 (默认)" : "Profile Default";
            }
            return lower switch
            {
                "5120x2160" => isChinese ? "5120×2160 · 5K 超宽 (21:9)" : "5120×2160 · 5K2K (21:9)",
                "5120x1440" => isChinese ? "5120×1440 · DQHD (32:9)" : "5120×1440 · DQHD (32:9)",
                "3840x2400" => isChinese ? "3840×2400 · 4K+ (16:10)" : "3840×2400 · 4K+ (16:10)",
                "3840x2160" => isChinese ? "3840×2160 · 4K (16:9)" : "3840×2160 · 4K (16:9)",
                "3840x1600" => isChinese ? "3840×1600 · 4K 超宽 (24:10)" : "3840×1600 · UW4K (24:10)",
                "3840x1080" => isChinese ? "3840×1080 · DFHD (32:9)" : "3840×1080 · DFHD (32:9)",
                "3440x1440" => isChinese ? "3440×1440 · 2K 超宽 (21:9)" : "3440×1440 · UWQHD (21:9)",
                "2880x1800" => isChinese ? "2880×1800 · 2.8K (16:10)" : "2880×1800 · 2.8K (16:10)",
                "2560x1600" => isChinese ? "2560×1600 · 2.5K (16:10)" : "2560×1600 · 2.5K (16:10)",
                "2560x1440" => isChinese ? "2560×1440 · 2K (16:9)" : "2560×1440 · 2K (16:9)",
                "2560x1080" => isChinese ? "2560×1080 · 1080p 超宽 (21:9)" : "2560×1080 · UWFHD (21:9)",
                "1920x1200" => isChinese ? "1920×1200 · 1200p (16:10)" : "1920×1200 · FHD+ (16:10)",
                "1920x1080" => isChinese ? "1920×1080 · 1080p (16:9)" : "1920×1080 · 1080p (16:9)",
                "1664x936" => "1664×936 · 936p (16:9)",
                "1280x720" => "1280×720 · 720p (16:9)",
                _ => trimmed
            };
        }

        if (string.IsNullOrEmpty(lower) || lower == "default")
        {
            return isChinese ? "默认" : "Default";
        }

        switch (keyLower)
        {
            case "upscaler":
                return lower switch
                {
                    "dlss" => "NVIDIA DLSS",
                    "fsr" => "AMD FSR",
                    "off" => isChinese ? "关闭 (自带 TAAU)" : "Off (Native TAAU)",
                    _ => Capitalize(trimmed)
                };

            case "upscaler_mode":
                return lower switch
                {
                    "native" => isChinese ? "原生 (DLAA)" : "Native (DLAA)",
                    "ultra quality" => isChinese ? "超高质量" : "Ultra Quality",
                    "quality" => isChinese ? "质量" : "Quality",
                    "balanced" => isChinese ? "平衡" : "Balanced",
                    "performance" => isChinese ? "性能" : "Performance",
                    "ultra performance" => isChinese ? "超高性能" : "Ultra Performance",
                    _ => CapitalizeWords(trimmed)
                };

            case "upscaler_sharpener":
                return lower switch
                {
                    "rcas" => "AMD RCAS",
                    "cas" => "AMD CAS",
                    "nis" => "NVIDIA NIS",
                    _ => trimmed.ToUpperInvariant()
                };

            case "taa":
                return lower switch
                {
                    "0" => isChinese ? "关闭 (0)" : "Off (0)",
                    "1" => isChinese ? "标准 (1)" : "Standard (1)",
                    "2" => isChinese ? "增强 (2)" : "Enhanced (2)",
                    _ => trimmed
                };

            case "frame_generation":
                return lower switch
                {
                    "off" => isChinese ? "关闭" : "Off",
                    "2x" or "3x" or "4x" => lower.ToUpperInvariant(),
                    _ => Capitalize(trimmed)
                };

            case "frame_generator":
                return lower switch
                {
                    "dlss" => "NVIDIA DLSS",
                    "fsr" => "AMD FSR",
                    "xess" => "Intel XeSS",
                    "skodar" => "Skodar",
                    _ => Capitalize(trimmed)
                };

            case "reflex":
                return lower switch
                {
                    "off" => isChinese ? "关闭" : "Off",
                    "on" => isChinese ? "开启" : "On",
                    "boost" => isChinese ? "开启 + 增强" : "On + Boost",
                    _ => Capitalize(trimmed)
                };

            case "rr_hit_filter":
                return lower switch
                {
                    "bilateral3" => isChinese ? "双边滤波 3x3" : "Bilateral 3x3",
                    "nearest" => isChinese ? "最近邻" : "Nearest",
                    "legacy" => isChinese ? "传统" : "Legacy",
                    _ => CapitalizeWords(trimmed)
                };

            case "rt_reflections":
                return lower switch
                {
                    "off" => isChinese ? "关闭" : "Off",
                    "crisp" => isChinese ? "锐利" : "Crisp",
                    "max" => isChinese ? "极致" : "Max",
                    "raw" => isChinese ? "原始 (Raw)" : "Raw",
                    "rr_light" => isChinese ? "轻量 RR" : "RR Light",
                    _ => CapitalizeWords(trimmed)
                };

            case "texture_detail":
                return lower switch
                {
                    "full" => isChinese ? "完整" : "Full",
                    "1 level down" => isChinese ? "降低 1 级" : "1 Level Down",
                    "2 levels down" => isChinese ? "降低 2 级" : "2 Levels Down",
                    _ => CapitalizeWords(trimmed)
                };

            case "display_mode":
                return lower switch
                {
                    "borderless" => isChinese ? "无边框全屏" : "Borderless Fullscreen",
                    "windowed" => isChinese ? "窗口模式" : "Windowed",
                    _ => CapitalizeWords(trimmed)
                };

            case "frame_rate":
            case "desired_fps":
                return int.TryParse(trimmed, out _) ? $"{trimmed} FPS" : Capitalize(trimmed);

            case "first_person_fov":
                return int.TryParse(trimmed, out _) ? $"{trimmed}°" : trimmed;

            case "panel_side":
                return lower switch
                {
                    "left" => isChinese ? "左上角" : "Top Left",
                    "right" => isChinese ? "右上角" : "Top Right",
                    _ => Capitalize(trimmed)
                };

            case "perf_overlay":
                return lower switch
                {
                    "off" => isChinese ? "关闭" : "Off",
                    "simple" => isChinese ? "简洁" : "Simple",
                    "full" => isChinese ? "完整" : "Full",
                    _ => Capitalize(trimmed)
                };

            case "perf_alerts":
                return lower switch
                {
                    "auto" => isChinese ? "自动" : "Auto",
                    "always" => isChinese ? "始终" : "Always",
                    "off" => isChinese ? "关闭" : "Off",
                    _ => Capitalize(trimmed)
                };

            case "graphics_quality_preset":
                return int.TryParse(trimmed, out _)
                    ? (isChinese ? $"档位 {trimmed}" : $"Tier {trimmed}")
                    : Capitalize(trimmed);

            case "upscaler_sharpening":
            case "motion_blur_scale":
                if (lower == "off") return isChinese ? "关闭" : "Off";
                return trimmed;

            case "directional_screen_space_shadow_quality":
                return lower == "0" ? (isChinese ? "关闭 (0)" : "Off (0)") : trimmed;

            case "decoration_resolution_shift":
                return lower == "0" ? (isChinese ? "原尺寸 (0)" : "Full (0)") : $"+{trimmed}";

            case "vehicle_hd_count":
                return int.TryParse(trimmed, out _)
                    ? (isChinese ? $"{trimmed} 辆" : trimmed)
                    : trimmed;

        }

        // Shared generic tokens across remaining settings
        return lower switch
        {
            "off" => isChinese ? "关闭" : "Off",
            "on" => isChinese ? "开启" : "On",
            "auto" => isChinese ? "自动" : "Auto",
            "always" => isChinese ? "始终" : "Always",
            "boost" => isChinese ? "开启 + 增强" : "On + Boost",
            "low" => isChinese ? "低" : "Low",
            "medium" => isChinese ? "中" : "Medium",
            "high" => isChinese ? "高" : "High",
            "ultra" => isChinese ? "超高" : "Ultra",
            "full" => isChinese ? "完整" : "Full",
            _ when trimmed.EndsWith('%') || double.TryParse(trimmed, out _) => trimmed,
            _ => CapitalizeWords(trimmed)
        };
    }

    public static string FormatMonitorChoice(string rawValue, IReadOnlyList<DisplayMonitorInfo> monitors, bool isChinese)
    {
        var lower = (rawValue ?? string.Empty).Trim().ToLowerInvariant();
        if (lower == "last") return isChinese ? "上次使用的显示器" : "Last Used Monitor";
        if (lower == "primary") return isChinese ? "主显示器" : "Primary Monitor";
        var found = monitors.FirstOrDefault(m => string.Equals(m.DeviceName, rawValue, StringComparison.OrdinalIgnoreCase));
        if (found is not null)
        {
            var shortDev = found.DeviceName.Replace(@"\\.\", "");
            var primarySuffix = found.IsPrimary ? (isChinese ? ", 主屏" : ", Primary") : string.Empty;
            return $"{shortDev} ({found.Width}x{found.Height} @ {found.RefreshRate}Hz{primarySuffix})";
        }
        return rawValue ?? string.Empty;
    }

    public static string FormatDualSenseInput(string rawValue, bool isChinese) => rawValue.ToLowerInvariant() switch
    {
        "auto" => isChinese ? "自动检测" : "Auto",
        "native" => isChinese ? "原生 HID" : "Native HID",
        "sdl" => "SDL",
        _ => Capitalize(rawValue)
    };

    public static string FormatDualSenseSpeaker(string rawValue, bool isChinese) => rawValue.ToLowerInvariant() switch
    {
        "both" => isChinese ? "手柄与主音频" : "Controller + Main Audio",
        "pad" => isChinese ? "仅手柄扬声器" : "Controller Speaker Only",
        "off" => isChinese ? "关闭" : "Off",
        _ => Capitalize(rawValue)
    };

    public static string FormatPrepareMode(string rawValue, bool isChinese) => rawValue.ToLowerInvariant() switch
    {
        "full" => isChinese ? "完整编译" : "Full",
        "balanced" => isChinese ? "均衡" : "Balanced",
        "fast" => isChinese ? "快速" : "Fast",
        _ => Capitalize(rawValue)
    };

    public static string FormatTheme(string rawValue, bool isChinese) => rawValue.ToLowerInvariant() switch
    {
        "system" => isChinese ? "跟随系统" : "System",
        "light" => isChinese ? "浅色" : "Light",
        "dark" => isChinese ? "深色" : "Dark",
        _ => Capitalize(rawValue)
    };

    private static string Capitalize(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return char.ToUpperInvariant(value[0]) + value[1..];
    }

    private static string CapitalizeWords(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var parts = value.Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts.Select(Capitalize));
    }
}
