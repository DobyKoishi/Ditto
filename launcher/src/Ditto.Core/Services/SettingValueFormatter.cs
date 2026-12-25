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

    public static bool IsSliderSetting(string settingKey) => SliderKeys.Contains(settingKey);

    public static IReadOnlyList<SettingChoiceOption> BuildChoices(SettingDefinition def, bool isChinese) =>
        def.Choices.Select(c => new SettingChoiceOption(c, FormatValue(def.Key, c, isChinese))).ToList();

    public static string FormatValue(string settingKey, string rawValue, bool isChinese)
    {
        var trimmed = (rawValue ?? string.Empty).Trim();
        var lower = trimmed.ToLowerInvariant();

        if (string.IsNullOrEmpty(lower) || lower == "default")
        {
            return isChinese ? "默认" : "Default";
        }

        switch (settingKey.ToLowerInvariant())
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

            case "dlss_preset":
            case "rr_preset":
                if (trimmed.Length == 1 && char.IsLetter(trimmed[0]))
                {
                    var letter = char.ToUpperInvariant(trimmed[0]);
                    return isChinese ? $"预设 {letter}" : $"Preset {letter}";
                }
                return trimmed.ToUpperInvariant();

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

            case "resolution":
                return trimmed;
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
