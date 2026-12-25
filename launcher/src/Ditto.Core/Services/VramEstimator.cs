using Ditto.Core.Models;

namespace Ditto.Core.Services;

public static class VramEstimator
{
    public static (int Width, int Height) ParseResolution(string? text, string consoleProfile)
    {
        if (!string.IsNullOrWhiteSpace(text) && !string.Equals(text, "default", StringComparison.OrdinalIgnoreCase))
        {
            var parts = text.Trim().ToLowerInvariant().Split('x');
            if (parts.Length == 2 &&
                int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) &&
                w >= 640 && h >= 360)
            {
                return (w, h);
            }
        }

        return string.Equals(consoleProfile, "series-s", StringComparison.OrdinalIgnoreCase)
            ? (1920, 1080)
            : (2560, 1440);
    }

    public static double ScaleFactorForMode(string? mode) => (mode ?? "quality").Trim().ToLowerInvariant() switch
    {
        "native" => 1.0,
        "ultra quality" => 0.77,
        "quality" => 2.0 / 3.0,
        "balanced" => 0.58,
        "performance" => 0.5,
        "ultra performance" => 1.0 / 3.0,
        _ => 2.0 / 3.0
    };

    public static (int Width, int Height) ComputeInternalResolution(int outW, int outH, string? upscaler, string? mode)
    {
        if (string.Equals(upscaler, "off", StringComparison.OrdinalIgnoreCase))
        {
            return (Align16(outW * (2.0 / 3.0)), Align16(outH * (2.0 / 3.0)));
        }

        var scale = ScaleFactorForMode(mode);
        if (Math.Abs(scale - 1.0) < 0.001)
        {
            return (outW, outH);
        }

        return (Align16(outW * scale), Align16(outH * scale));
    }

    public static VramEstimateResult Estimate(
        IReadOnlyDictionary<string, string> settings,
        string consoleProfile,
        double gpuVramGb)
    {
        string Get(string key, string fallback = "default") =>
            settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;

        var isSeriesS = string.Equals(consoleProfile, "series-s", StringComparison.OrdinalIgnoreCase);
        var (outW, outH) = ParseResolution(Get("resolution"), consoleProfile);
        var upscaler = Get("upscaler", "dlss");
        var mode = Get("upscaler_mode", "quality");
        var (inW, inH) = ComputeInternalResolution(outW, outH, upscaler, mode);

        var outMp = (outW * (double)outH) / 1_000_000.0;
        var inMp = (inW * (double)inH) / 1_000_000.0;

        var items = new List<VramBreakdownItem>();

        var baseGb = isSeriesS ? 3.2 : 4.2;
        items.Add(new VramBreakdownItem("vram_item_base", baseGb, null));

        var textureDetail = Get("texture_detail", "full").ToLowerInvariant();
        var texGb = textureDetail switch
        {
            "2 levels down" => isSeriesS ? 0.9 : 1.2,
            "1 level down" => isSeriesS ? 1.7 : 2.2,
            _ => isSeriesS ? 2.6 : 3.3
        };
        items.Add(new VramBreakdownItem("vram_item_textures", texGb, "texture_detail"));

        var targetsGb = (outMp * 0.24) + (inMp * 0.55);
        items.Add(new VramBreakdownItem("vram_item_targets", Math.Round(targetsGb, 2), "resolution"));

        if (IsOn(Get("ray_reconstruction", "off")))
        {
            items.Add(new VramBreakdownItem("vram_item_rr", 0.45, "ray_reconstruction"));
        }

        if (IsOn(Get("raw_reflections", "off")))
        {
            items.Add(new VramBreakdownItem("vram_item_raw_refl", 0.22 + (inMp * 0.08), "raw_reflections"));
        }

        if (IsOn(Get("full_reflections", "off")))
        {
            items.Add(new VramBreakdownItem("vram_item_full_refl", 0.25, "full_reflections"));
        }

        var fg = Get("frame_generation", "off").ToLowerInvariant();
        if (fg is "2x" or "3x" or "4x")
        {
            var extra = fg == "2x" ? 0.45 : fg == "3x" ? 0.55 : 0.65;
            items.Add(new VramBreakdownItem("vram_item_fg", extra + (outMp * 0.06), "frame_generation"));
        }

        if (IsOn(Get("frame_warp", "off")))
        {
            items.Add(new VramBreakdownItem("vram_item_warp", 0.15, "frame_warp"));
        }

        if (IsOn(Get("neural_rendering", "off")))
        {
            var nrScale = Get("neural_rendering_scale", "100%");
            var nrGb = nrScale switch { "25%" => 0.4, "50%" => 0.7, "75%" => 1.0, _ => 1.35 };
            items.Add(new VramBreakdownItem("vram_item_nr", nrGb, "neural_rendering"));
        }

        var isUltraRefl = string.Equals(Get("reflection_quality"), "ultra", StringComparison.OrdinalIgnoreCase);
        var isUltraRt = string.Equals(Get("rt_local_shadows"), "ultra", StringComparison.OrdinalIgnoreCase);
        if (isUltraRefl || isUltraRt)
        {
            items.Add(new VramBreakdownItem("vram_item_detail", (isUltraRefl ? 0.2 : 0.0) + (isUltraRt ? 0.2 : 0.0), "reflection_quality"));
        }

        var total = items.Sum(i => i.Gigabytes);
        var minGb = Math.Round(Math.Max(2.0, total - 0.5), 1);
        var maxGb = Math.Round(total + 0.6, 1);

        var budget = gpuVramGb > 0 ? Math.Round(gpuVramGb - 1.2, 1) : 10.0;
        var status = maxGb <= budget * 0.9 ? "fit"
            : minGb <= budget ? "tight"
            : "over";

        return new VramEstimateResult(outW, outH, inW, inH, minGb, maxGb, Math.Max(4.0, budget), status, items);
    }

    public static IReadOnlyList<TrimSuggestion> SuggestTrimToFit(
        IReadOnlyDictionary<string, string> settings,
        string consoleProfile,
        double gpuVramGb)
    {
        var working = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase);
        var suggestions = new List<TrimSuggestion>();

        bool Fits() => Estimate(working, consoleProfile, gpuVramGb).Status == "fit";

        void TryChange(string key, string nextValue, double approxSave)
        {
            if (Fits()) return;
            var cur = working.TryGetValue(key, out var v) ? v : "default";
            if (string.Equals(cur, nextValue, StringComparison.OrdinalIgnoreCase)) return;
            if (nextValue == "off" && !IsOn(cur)) return;

            working[key] = nextValue;
            suggestions.Add(new TrimSuggestion(key, cur, nextValue, approxSave));
        }

        TryChange("neural_rendering", "off", 1.1);
        TryChange("frame_warp", "off", 0.15);
        TryChange("raw_reflections", "off", 0.35);
        TryChange("full_reflections", "off", 0.25);

        if (!Fits())
        {
            var tex = working.TryGetValue("texture_detail", out var t) ? t.ToLowerInvariant() : "full";
            if (tex == "full" || tex == "default")
            {
                TryChange("texture_detail", "1 level down", 1.0);
            }
            if (!Fits())
            {
                TryChange("texture_detail", "2 levels down", 0.9);
            }
        }

        if (!Fits())
        {
            var mode = working.TryGetValue("upscaler_mode", out var m) ? m.ToLowerInvariant() : "quality";
            if (mode is "native" or "ultra quality")
            {
                TryChange("upscaler_mode", "quality", 0.4);
            }
            if (!Fits())
            {
                TryChange("upscaler_mode", "balanced", 0.25);
            }
            if (!Fits())
            {
                TryChange("upscaler_mode", "performance", 0.25);
            }
        }

        return suggestions;
    }

    private static int Align16(double value) => Math.Max(16, (int)Math.Round(value / 16.0) * 16);

    private static bool IsOn(string value) =>
        value.Equals("on", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("true", StringComparison.OrdinalIgnoreCase);
}
