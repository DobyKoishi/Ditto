using System.Text.RegularExpressions;
using Ditto.Core.Models;
using Ditto.Core.Services;
using Xunit;

namespace Ditto.Core.Tests;

public sealed partial class SettingCatalogParityTests
{
    private static readonly string[] ExpectedDlssPresets = ["M", "L", "K", "J", "E"];

    public sealed record RustSettingEntry(
        string Key,
        string? TargetVariant,
        IReadOnlyList<string> Choices,
        bool IniOnly);

    public sealed record RustSettingsCatalog(
        IReadOnlyDictionary<string, RustSettingEntry> Settings,
        IReadOnlyDictionary<string, string> LayerDefaults);

    [Fact]
    public void SettingCatalog_MatchesRustSettingsTableWithZeroDrift()
    {
        var rust = LoadRustSettingsCatalog();
        Assert.NotEmpty(rust.Settings);

        var errors = ValidateParity(SettingCatalog.All, SettingCatalog.ResolutionChoices, rust);
        Assert.True(errors.Count == 0, "Setting catalog parity violations:\n" + string.Join("\n", errors));
    }

    [Fact]
    public void SettingCatalog_ExcludesUnbackedAndIdleKeys()
    {
        foreach (var removed in new[] { "color_filter", "frame_pacing", "perf_alerts", "frame_warp" })
        {
            Assert.Null(SettingCatalog.Find(removed));
        }
    }

    [Fact]
    public void RuntimeLaunchBuilder_ExportsPerfOverlayEnvVarWhenNonDefault()
    {
        var config = new LauncherConfig
        {
            Paths = new LauncherPaths
            {
                RuntimeExe = Path.Combine("ditto", "bin", "hustler.exe"),
                GameDir = Path.Combine("ditto", "game"),
                DataDir = Path.Combine("ditto", "data"),
                CacheDir = Path.Combine("ditto", "cache")
            }
        };

        var withSimple = RuntimeLaunchBuilder.BuildPlayStartInfo(
            config,
            new Dictionary<string, string> { ["perf_overlay"] = "simple" });
        Assert.Equal("simple", withSimple.Environment["LARP_PERF_OVERLAY"]);

        var withFull = RuntimeLaunchBuilder.BuildPlayStartInfo(
            config,
            new Dictionary<string, string> { ["perf_overlay"] = "full" });
        Assert.Equal("full", withFull.Environment["LARP_PERF_OVERLAY"]);

        var withDefault = RuntimeLaunchBuilder.BuildPlayStartInfo(
            config,
            new Dictionary<string, string> { ["perf_overlay"] = "default" });
        Assert.False(withDefault.Environment.ContainsKey("LARP_PERF_OVERLAY"));
    }

    [Fact]
    public void ParityValidator_FailsOnMissingKey()
    {
        var rust = LoadRustSettingsCatalog();
        var mutated = SettingCatalog.All.ToList();
        mutated.Add(new SettingDefinition(
            "nonexistent_setting_key",
            SettingSection.Picture,
            "effects",
            "set_test",
            "desc_test",
            ["default", "off", "on"],
            "off",
            SettingApplyTiming.Live,
            "none",
            "none",
            "none"));

        var errors = ValidateParity(mutated, SettingCatalog.ResolutionChoices, rust);
        Assert.Contains(errors, e => e.Contains("nonexistent_setting_key", StringComparison.Ordinal));
    }

    [Fact]
    public void ParityValidator_FailsOnUnsupportedChoice()
    {
        var rust = LoadRustSettingsCatalog();
        var mutated = SettingCatalog.All
            .Select(def => def.Key == "upscaler_sharpener"
                ? def with { Choices = ["default", "rcas", "cas", "nis"] }
                : def)
            .ToList();

        var errors = ValidateParity(mutated, SettingCatalog.ResolutionChoices, rust);
        Assert.Contains(errors, e =>
            e.Contains("upscaler_sharpener", StringComparison.Ordinal) &&
            e.Contains("nis", StringComparison.Ordinal));
    }

    [Fact]
    public void ParityValidator_FailsOnMismatchedOrUnsortedResolutions()
    {
        var rust = LoadRustSettingsCatalog();
        var unsorted = SettingCatalog.ResolutionChoices.ToArray();
        (unsorted[1], unsorted[2]) = (unsorted[2], unsorted[1]);

        var errors = ValidateParity(SettingCatalog.All, unsorted, rust);
        Assert.Contains(errors, e => e.Contains("ResolutionChoices", StringComparison.Ordinal));
    }

    [Fact]
    public void ParityValidator_FailsOnInvalidDlssPreset()
    {
        var rust = LoadRustSettingsCatalog();
        var mutated = SettingCatalog.All
            .Select(def => def.Key == "dlss_preset"
                ? def with { Choices = ["A", "M", "L", "K", "J", "E"], DefaultValue = "E" }
                : def)
            .ToList();

        var errors = ValidateParity(mutated, SettingCatalog.ResolutionChoices, rust);
        Assert.Contains(errors, e => e.Contains("dlss_preset", StringComparison.Ordinal));
    }

    private static List<string> ValidateParity(
        IReadOnlyList<SettingDefinition> catalog,
        IReadOnlyList<string> resolutionChoices,
        RustSettingsCatalog rust)
    {
        var errors = new List<string>();

        foreach (var def in catalog)
        {
            if (!rust.Settings.TryGetValue(def.Key, out var rustEntry))
            {
                errors.Add($"Missing Rust key for launcher setting `{def.Key}`.");
                continue;
            }

            if (rustEntry.IniOnly)
            {
                errors.Add($"Launcher setting `{def.Key}` targets an `ini_only()` Rust setting.");
            }

            var rustChoices = new HashSet<string>(rustEntry.Choices, StringComparer.OrdinalIgnoreCase);
            foreach (var choice in def.Choices)
            {
                if (string.Equals(choice, "default", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!rustChoices.Contains(choice))
                {
                    errors.Add($"Unsupported choice `{def.Key}={choice}` (Rust accepts: {string.Join(", ", rustEntry.Choices)}).");
                }
            }
        }

        // Resolution parity and strict descending (width, height) order
        var csharpRes = resolutionChoices
            .Where(c => !string.Equals(c, "default", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (!rust.Settings.TryGetValue("resolution", out var rustResEntry))
        {
            errors.Add("Rust settings.rs is missing `resolution`.");
        }
        else if (!csharpRes.SequenceEqual(rustResEntry.Choices, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"ResolutionChoices mismatch between C# ({string.Join(", ", csharpRes)}) and Rust ({string.Join(", ", rustResEntry.Choices)}).");
        }

        for (var i = 1; i < csharpRes.Count; i++)
        {
            var prev = ParseResolution(csharpRes[i - 1]);
            var curr = ParseResolution(csharpRes[i]);
            if (prev is null || curr is null ||
                prev.Value.Width < curr.Value.Width ||
                (prev.Value.Width == curr.Value.Width && prev.Value.Height <= curr.Value.Height))
            {
                errors.Add($"ResolutionChoices is not in strict descending (width, height) order at `{csharpRes[i - 1]}` -> `{csharpRes[i]}`.");
            }
        }

        // DLSS preset parity (AGENTS.md Hard Invariant #3)
        var csharpDlss = catalog.FirstOrDefault(s => string.Equals(s.Key, "dlss_preset", StringComparison.OrdinalIgnoreCase));
        if (csharpDlss is null)
        {
            errors.Add("C# SettingCatalog is missing `dlss_preset`.");
        }
        else
        {
            if (!csharpDlss.Choices.SequenceEqual(ExpectedDlssPresets, StringComparer.Ordinal))
            {
                errors.Add($"C# `dlss_preset` choices must be [{string.Join(", ", ExpectedDlssPresets)}], found [{string.Join(", ", csharpDlss.Choices)}].");
            }
            if (!string.Equals(csharpDlss.DefaultValue, "M", StringComparison.Ordinal))
            {
                errors.Add($"C# `dlss_preset` default must be `M`, found `{csharpDlss.DefaultValue}`.");
            }
        }

        if (!rust.Settings.TryGetValue("dlss_preset", out var rustDlss))
        {
            errors.Add("Rust settings.rs is missing `dlss_preset`.");
        }
        else if (!rustDlss.Choices.SequenceEqual(ExpectedDlssPresets, StringComparer.Ordinal))
        {
            errors.Add($"Rust `dlss_preset` choices must be [{string.Join(", ", ExpectedDlssPresets)}], found [{string.Join(", ", rustDlss.Choices)}].");
        }

        if (!rust.LayerDefaults.TryGetValue("DlssPreset", out var rustDlssDefault) ||
            !string.Equals(rustDlssDefault, "M", StringComparison.Ordinal))
        {
            errors.Add($"Rust `Target::DlssPreset.layer_default()` must be `M`, found `{rustDlssDefault ?? "<missing>"}`.");
        }

        // Sharpener default parity
        var csharpSharpener = catalog.FirstOrDefault(s => string.Equals(s.Key, "upscaler_sharpener", StringComparison.OrdinalIgnoreCase));
        if (csharpSharpener is null || !string.Equals(csharpSharpener.DefaultValue, "cas", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"C# `upscaler_sharpener` default must be `cas`, found `{csharpSharpener?.DefaultValue ?? "<missing>"}`.");
        }
        if (!rust.LayerDefaults.TryGetValue("Sharpener", out var rustSharpenerDefault) ||
            !string.Equals(rustSharpenerDefault, "cas", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Rust `Target::Sharpener.layer_default()` must be `cas`, found `{rustSharpenerDefault ?? "<missing>"}`.");
        }

        return errors;
    }

    private static (int Width, int Height)? ParseResolution(string text)
    {
        var parts = text.Split('x', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var w) || !int.TryParse(parts[1], out var h))
        {
            return null;
        }
        return (w, h);
    }

    private static RustSettingsCatalog LoadRustSettingsCatalog()
    {
        var settingsRsPath = FindRustSettingsPath();
        var source = File.ReadAllText(settingsRsPath);
        return ParseRustSettings(source);
    }

    private static string FindRustSettingsPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "crates", "larp-game", "src", "settings.rs");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not locate crates/larp-game/src/settings.rs from test output directory.");
    }

    private static RustSettingsCatalog ParseRustSettings(string source)
    {
        // 1. Parse choice slice constants (const NAME: &[Choice] = &[ ... ];)
        var choiceConstants = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (Match match in ChoiceConstRegex().Matches(source))
        {
            var name = match.Groups["name"].Value;
            var body = match.Groups["body"].Value;
            choiceConstants[name] = ExtractChoiceTexts(body);
        }

        // 2. Parse Target::layer_default()
        var layerDefaults = new Dictionary<string, string>(StringComparer.Ordinal);
        var layerDefaultMatch = LayerDefaultBlockRegex().Match(source);
        if (layerDefaultMatch.Success)
        {
            var body = layerDefaultMatch.Groups["body"].Value;
            foreach (Match arm in LayerDefaultArmRegex().Matches(body))
            {
                var value = arm.Groups["value"].Value;
                foreach (Match variant in TargetVariantRegex().Matches(arm.Groups["targets"].Value))
                {
                    layerDefaults[variant.Groups["name"].Value] = value;
                }
            }
        }

        // 3. Parse ini_only() target variants
        var iniOnlyTargets = new HashSet<string>(StringComparer.Ordinal);
        var iniOnlyMatch = IniOnlyBlockRegex().Match(source);
        if (iniOnlyMatch.Success)
        {
            foreach (Match variant in TargetVariantRegex().Matches(iniOnlyMatch.Groups["body"].Value))
            {
                iniOnlyTargets.Add(variant.Groups["name"].Value);
            }
        }

        // 4. Extract SETTINGS slice body
        var settingsMarker = "pub const SETTINGS: &[Setting] = &[";
        var startIdx = source.IndexOf(settingsMarker, StringComparison.Ordinal);
        Assert.True(startIdx >= 0, "Could not find `pub const SETTINGS` in settings.rs.");
        var testModIdx = source.IndexOf("#[cfg(test)]", startIdx, StringComparison.Ordinal);
        var settingsSection = testModIdx > startIdx
            ? source[startIdx..testModIdx]
            : source[startIdx..];

        var entries = new Dictionary<string, RustSettingEntry>(StringComparer.OrdinalIgnoreCase);

        // 4a. Parse `Setting { ... }` entries
        foreach (Match match in SettingStructRegex().Matches(settingsSection))
        {
            var block = match.Groups["body"].Value;
            var keyMatch = KeyFieldRegex().Match(block);
            if (!keyMatch.Success)
            {
                continue;
            }

            var key = keyMatch.Groups["key"].Value;
            var targetMatch = TargetFieldRegex().Match(block);
            var targetVariant = targetMatch.Success ? targetMatch.Groups["variant"].Value : null;
            var choices = ResolveChoicesFromStruct(block, choiceConstants);
            var iniOnly = targetVariant is not null && iniOnlyTargets.Contains(targetVariant);

            entries[key] = new RustSettingEntry(key, targetVariant, choices, iniOnly);
        }

        // 4b. Parse `untested("key", ..., choices, ...)` entries
        foreach (Match match in UntestedCallRegex().Matches(settingsSection))
        {
            var key = match.Groups["key"].Value;
            var choicesExpr = match.Groups["choices"].Value.Trim();
            var choices = ResolveChoicesExpr(choicesExpr, choiceConstants);
            entries[key] = new RustSettingEntry(key, null, choices, IniOnly: false);
        }

        return new RustSettingsCatalog(entries, layerDefaults);
    }

    private static IReadOnlyList<string> ResolveChoicesFromStruct(
        string block,
        IReadOnlyDictionary<string, IReadOnlyList<string>> choiceConstants)
    {
        var degreesMatch = DegreesChoicesRegex().Match(block);
        if (degreesMatch.Success)
        {
            return NumberTokenRegex()
                .Matches(degreesMatch.Groups["nums"].Value)
                .Select(m => m.Value)
                .ToList();
        }

        var inlineMatch = InlineChoicesRegex().Match(block);
        if (inlineMatch.Success)
        {
            return ExtractChoiceTexts(inlineMatch.Groups["body"].Value);
        }

        var constMatch = ConstChoicesRegex().Match(block);
        if (constMatch.Success && choiceConstants.TryGetValue(constMatch.Groups["name"].Value, out var list))
        {
            return list;
        }

        throw new InvalidOperationException($"Could not parse `choices:` in Rust Setting block:\n{block}");
    }

    private static IReadOnlyList<string> ResolveChoicesExpr(
        string expr,
        IReadOnlyDictionary<string, IReadOnlyList<string>> choiceConstants)
    {
        if (choiceConstants.TryGetValue(expr, out var list))
        {
            return list;
        }
        if (expr.StartsWith("&[", StringComparison.Ordinal))
        {
            return ExtractChoiceTexts(expr);
        }
        throw new InvalidOperationException($"Could not resolve Rust choices expression: {expr}");
    }

    private static IReadOnlyList<string> ExtractChoiceTexts(string body) =>
        ChoiceCallRegex()
            .Matches(body)
            .Select(m => m.Groups["text"].Value)
            .ToList();

    [GeneratedRegex(@"const\s+(?<name>[A-Z0-9_]+)\s*:\s*&\[Choice\]\s*=\s*&\[(?<body>[\s\S]*?)\];")]
    private static partial Regex ChoiceConstRegex();

    [GeneratedRegex(@"pub\s+const\s+fn\s+layer_default\s*\(self\)\s*->\s*Option<&'static\s+str>\s*\{(?<body>[\s\S]*?)\n\s*\}")]
    private static partial Regex LayerDefaultBlockRegex();

    [GeneratedRegex(@"(?<targets>Target::[A-Za-z0-9_|()\s_]+?)\s*=>\s*Some\(""(?<value>[^""]*)""\)")]
    private static partial Regex LayerDefaultArmRegex();

    [GeneratedRegex(@"pub\s+const\s+fn\s+ini_only\s*\(&self\)\s*->\s*bool\s*\{(?<body>[\s\S]*?)\}")]
    private static partial Regex IniOnlyBlockRegex();

    [GeneratedRegex(@"Target::(?<name>[A-Za-z0-9_]+)")]
    private static partial Regex TargetVariantRegex();

    [GeneratedRegex(@"Setting\s*\{(?<body>[\s\S]*?)\n\s*\},")]
    private static partial Regex SettingStructRegex();

    [GeneratedRegex(@"key:\s*""(?<key>[^""]+)""")]
    private static partial Regex KeyFieldRegex();

    [GeneratedRegex(@"target:\s*Target::(?<variant>[A-Za-z0-9_]+)")]
    private static partial Regex TargetFieldRegex();

    [GeneratedRegex(@"choices:\s*degrees!\[(?<nums>[\s\S]*?)\]")]
    private static partial Regex DegreesChoicesRegex();

    [GeneratedRegex(@"choices:\s*&\[(?<body>[\s\S]*?)\],")]
    private static partial Regex InlineChoicesRegex();

    [GeneratedRegex(@"choices:\s*(?<name>[A-Z0-9_]+)\s*,")]
    private static partial Regex ConstChoicesRegex();

    [GeneratedRegex(@"untested\(\s*""(?<key>[^""]+)""\s*,\s*""[^""]*""\s*,\s*""[^""]*""\s*,\s*0x[0-9a-fA-F]+\s*,\s*Kind::[A-Za-z0-9_]+\s*,\s*(?<choices>&\[[\s\S]*?\]|[A-Z0-9_]+)\s*,\s*When::")]
    private static partial Regex UntestedCallRegex();

    [GeneratedRegex(@"\bc\(\s*""(?<text>[^""]+)""")]
    private static partial Regex ChoiceCallRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberTokenRegex();
}
