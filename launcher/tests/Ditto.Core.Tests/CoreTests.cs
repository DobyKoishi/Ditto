using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Ditto.Core.Localization;
using Ditto.Core.Models;
using Ditto.Core.Services;
using Xunit;

namespace Ditto.Core.Tests;

public sealed class CoreTests
{
    [Fact]
    public void SettingsIni_PreservesCommentsAndUnknownKeys()
    {
        var raw = """
            ; top comment
            [picture]
            ; resolution note
            resolution = 2560x1440
            unknown_key = keep_me

            [untested]
            reflection_quality = ultra

            [layer]
            """;

        var doc = SettingsIniDocument.Parse(raw);
        doc.Set("resolution", "1920x1080", SettingSection.Picture);
        doc.Set("raw_reflections", "on", SettingSection.Picture);

        var text = doc.ToText();
        Assert.Contains("; top comment", text);
        Assert.Contains("; resolution note", text);
        Assert.Contains("unknown_key = keep_me", text);
        Assert.Contains("resolution = 1920x1080", text);
        Assert.Contains("raw_reflections = on", text);
        Assert.Contains("reflection_quality = ultra", text);
    }

    [Fact]
    public void SettingsIni_AtomicSaveInTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ditto-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "settings.ini");
            var doc = SettingsIniDocument.CreateDefault();
            doc.Set("upscaler", "dlss", SettingSection.Picture);
            SettingsIniStore.Save(path, doc, createInitialBackup: false);

            var reloaded = SettingsIniStore.Load(path);
            Assert.Equal("dlss", reloaded.Get("upscaler"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PresetCatalog_ContainsAllFourAndRoundTripsUndo()
    {
        Assert.Equal(4, PresetCatalog.All.Count);
        Assert.NotNull(PresetCatalog.Find(PresetCatalog.SeriesSId));
        Assert.NotNull(PresetCatalog.Find(PresetCatalog.SeriesXId));
        Assert.NotNull(PresetCatalog.Find(PresetCatalog.SeriesXAdvancedId));
        Assert.NotNull(PresetCatalog.Find(PresetCatalog.Ps5ProId));

        var doc = SettingsIniDocument.CreateDefault();
        doc.Set("resolution", "3440x1440", SettingSection.Picture);
        doc.Set("upscaler", "fsr", SettingSection.Picture);
        doc.Set("upscaler_mode", "balanced", SettingSection.Picture);
        doc.Set("dlss_preset", "K", SettingSection.Picture);
        doc.Set("frame_generation", "off", SettingSection.Picture);
        doc.Set("frame_rate", "40", SettingSection.Picture);
        doc.Set("hdr", "off", SettingSection.Picture);
        doc.Set("display_mode", "windowed", SettingSection.Picture);

        var adv = PresetCatalog.Find(PresetCatalog.SeriesXAdvancedId)!;
        var pro = PresetCatalog.Find(PresetCatalog.Ps5ProId)!;

        PresetCatalog.ApplyPreset(doc, adv);
        Assert.Equal(PresetCatalog.SeriesXAdvancedId, PresetCatalog.DetectMatchingPreset(doc, "series-x"));
        Assert.Equal("ultra", doc.Get("reflection_quality"));
        Assert.Equal("on", doc.Get("raw_reflections"));
        // Presets must never overwrite player resolution, display, frame-rate, or upscaler preferences.
        Assert.Equal("3440x1440", doc.Get("resolution"));
        Assert.Equal("fsr", doc.Get("upscaler"));
        Assert.Equal("balanced", doc.Get("upscaler_mode"));
        Assert.Equal("K", doc.Get("dlss_preset"));
        Assert.Equal("off", doc.Get("frame_generation"));
        Assert.Equal("40", doc.Get("frame_rate"));
        Assert.Equal("off", doc.Get("hdr"));
        Assert.Equal("windowed", doc.Get("display_mode"));

        var snap = PresetCatalog.CaptureSnapshot(doc, "series-x", pro);
        PresetCatalog.ApplyPreset(doc, pro);
        Assert.Equal(PresetCatalog.Ps5ProId, PresetCatalog.DetectMatchingPreset(doc, "series-x"));
        Assert.Equal("off", doc.Get("vrs_enabled"));
        Assert.Equal("ultra", doc.Get("rt_local_shadows"));

        PresetCatalog.RestoreSnapshot(doc, snap);
        Assert.Equal(PresetCatalog.SeriesXAdvancedId, PresetCatalog.DetectMatchingPreset(doc, "series-x"));
    }

    [Fact]
    public void Localization_EnAndZhCnHaveFullParityAndNoEmDash()
    {
        var enKeys = StringsEn.Map.Keys.ToHashSet(StringComparer.Ordinal);
        var zhKeys = StringsZhCn.Map.Keys.ToHashSet(StringComparer.Ordinal);

        Assert.Equal(enKeys, zhKeys);
        foreach (var (k, v) in StringsEn.Map)
        {
            Assert.False(string.IsNullOrWhiteSpace(v), $"EN empty: {k}");
            Assert.DoesNotContain("\u2014", v);
        }
        foreach (var (k, v) in StringsZhCn.Map)
        {
            Assert.False(string.IsNullOrWhiteSpace(v), $"ZH empty: {k}");
            Assert.DoesNotContain("\u2014", v);
        }
    }

    [Fact]
    public void RuntimeLaunchBuilder_BuildsDittoAndVodkaCommands()
    {
        var dittoCore = new LauncherConfig
        {
            Paths = new LauncherPaths
            {
                RuntimeExe = @"D:\Games\GTA VI\Ditto\bin\ditto.exe",
                GameDir = @"D:\Games\GTA VI\game",
                DataDir = @"D:\Games\GTA VI\data",
                CacheDir = @"D:\Games\GTA VI\cache"
            },
            Launch = new LaunchOptions { SkipIntro = true, CompileThreads = 8, ConsoleProfile = "series-x" },
            CustomEnvVars = new Dictionary<string, string> { ["LARP_HITCH_MS"] = "100" }
        };

        Assert.Equal(RuntimeKind.Ditto, RuntimeLaunchBuilder.DetectRuntimeKind(@"D:\Ditto\core\hustler.exe"));
        Assert.Equal(RuntimeKind.Ditto, RuntimeLaunchBuilder.DetectRuntimeKind(@"D:\Ditto\bin\ditto-core.exe"));
        Assert.Equal(@"D:\Ditto", RuntimeLaunchBuilder.GetRuntimeRoot(@"D:\Ditto\core\hustler.exe"));
        Assert.Equal(@"D:\Ditto", RuntimeLaunchBuilder.GetRuntimeRoot(@"D:\Ditto\bin\hustler.exe"));

        var settings = new Dictionary<string, string> { ["resolution"] = "2560x1440", ["frame_rate"] = "60", ["display_mode"] = "borderless" };
        var play = RuntimeLaunchBuilder.BuildPlayStartInfo(dittoCore, settings);
        Assert.Contains("-skipToIIS", play.ArgumentList);
        Assert.Equal("2560x1440", play.Environment["LARP_RESOLUTION"]);
        Assert.Equal("100", play.Environment["LARP_HITCH_MS"]);

        var compile = RuntimeLaunchBuilder.BuildCompileStartInfo(dittoCore);
        var expectedCompileThreads = Math.Clamp(8, 1, Math.Max(1, Environment.ProcessorCount));
        Assert.Equal(expectedCompileThreads.ToString(), compile.Environment["LARP_PC_RENDER_COMPILE"]);

        // RuntimeLibraryService resolves a valid target directory even before hustler.exe is built.
        var statuses = RuntimeLibraryService.InspectAll(@"D:\Ditto\core\hustler.exe");
        Assert.NotEmpty(statuses);
        Assert.EndsWith(@"core\dlss", statuses.First(s => s.Spec.Id == "dlss").TargetDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(8, 2, "2")]
    [InlineData(8, 16, "8")]
    [InlineData(0, 8, "1")]
    [InlineData(-4, 8, "1")]
    [InlineData(8, 0, "1")]
    [InlineData(8, -2, "1")]
    public void RuntimeLaunchBuilder_BuildCompileStartInfo_ClampsCompileThreadsDeterministically(
        int compileThreads, int processorCount, string expected)
    {
        var config = new LauncherConfig
        {
            Paths = new LauncherPaths
            {
                RuntimeExe = Path.Combine("ditto", "bin", "ditto.exe"),
                GameDir = Path.Combine("ditto", "game"),
                DataDir = Path.Combine("ditto", "data"),
                CacheDir = Path.Combine("ditto", "cache")
            },
            Launch = new LaunchOptions { CompileThreads = compileThreads, ConsoleProfile = "series-x" }
        };

        var compile = RuntimeLaunchBuilder.BuildCompileStartInfo(config, processorCount);
        Assert.Equal(expected, compile.Environment["LARP_PC_RENDER_COMPILE"]);
    }

    [Fact]
    public void RuntimeLaunchBuilder_BuildCompileStartInfo_PreservesCustomEnvVarOverride()
    {
        var config = new LauncherConfig
        {
            Paths = new LauncherPaths
            {
                RuntimeExe = Path.Combine("ditto", "bin", "ditto.exe"),
                GameDir = Path.Combine("ditto", "game"),
                DataDir = Path.Combine("ditto", "data"),
                CacheDir = Path.Combine("ditto", "cache")
            },
            Launch = new LaunchOptions { CompileThreads = 8, ConsoleProfile = "series-x" },
            CustomEnvVars = new Dictionary<string, string> { ["LARP_PC_RENDER_COMPILE"] = "12" }
        };

        var compile = RuntimeLaunchBuilder.BuildCompileStartInfo(config, processorCount: 2);
        Assert.Equal("12", compile.Environment["LARP_PC_RENDER_COMPILE"]);
    }

    [Fact]
    public void VramEstimator_Aligns16PixelsAndSuggestsTrim()
    {
        var (w, h) = VramEstimator.ComputeInternalResolution(2560, 1440, "dlss", "quality");
        Assert.Equal(0, w % 16);
        Assert.Equal(0, h % 16);
        Assert.Equal((1712, 960), (w, h));

        var heavy = new Dictionary<string, string>
        {
            ["resolution"] = "3840x2160",
            ["upscaler"] = "dlss",
            ["upscaler_mode"] = "native",
            ["texture_detail"] = "full",
            ["ray_reconstruction"] = "on",
            ["raw_reflections"] = "on",
            ["full_reflections"] = "on",
            ["frame_generation"] = "4x",
            ["neural_rendering"] = "on"
        };

        var est = VramEstimator.Estimate(heavy, "series-x", 8.0);
        Assert.Equal("over", est.Status);

        var suggestions = VramEstimator.SuggestTrimToFit(heavy, "series-x", 8.0);
        Assert.NotEmpty(suggestions);
        Assert.Equal("neural_rendering", suggestions[0].SettingKey);
    }

    [Fact]
    public void PresetCatalog_DetectsExactSeriesXAdvancedSettingsIni()
    {
        var sampleIni = """
            [picture]
            resolution = 2560x1440
            display_mode = borderless
            dlss_preset = M
            hdr = on
            frame_rate = 60
            texture_detail = full
            first_person = off
            upscaler_sharpening = 0.2
            upscaler_mode = quality
            ray_reconstruction = on
            rr_preset = default
            rr_hit_filter = bilateral3
            raw_reflections = on
            full_reflections = on
            rt_reflections = off
            frame_generation = 2x
            frame_generator = dlss
            reflex = on
            frame_warp = on
            taa = 0
            upscaler = dlss
            upscaler_sharpener = cas

            [untested]
            desired_fps = 60
            graphics_quality_preset = 3
            bvh_quality = high
            global_illumination_quality = high
            rt_directional_shadows = low
            rt_local_shadows = low
            rt_lod_light_shadows = off
            shadow_alpha_shadow_quality = high
            shadow_alpha_tinted_shadows = on
            shadow_long_shadows = on
            shadow_soft_shadows = medium
            directional_shadow_quality = low
            local_shadow_quality = low
            directional_screen_space_shadow_quality = 2
            lighting_quality = high
            reflection_quality = ultra
            subsurface_scatter_quality = high
            pom_quality = high
            water_lighting_quality = high
            water_surface_wave_sim_quality = high
            timecycle_quality = high
            damage_models_enabled = on
            """;

        var doc = SettingsIniDocument.Parse(sampleIni);
        Assert.Equal(PresetCatalog.SeriesXAdvancedId, PresetCatalog.DetectMatchingPreset(doc, "series-x"));
    }

    [Fact]
    public void LaunchOptions_EnablesNativeModsByDefaultAndEmitsNewRuntimeEnvVars()
    {
        var opts = new LaunchOptions();
        Assert.False(opts.DisableNativeMods);
        Assert.True(opts.EnableReShade);
        Assert.Equal("both", opts.DualSenseSpeaker);
        Assert.Equal(100, opts.DualSenseSpeakerVolume);

        var cfg = new LauncherConfig
        {
            Paths = new LauncherPaths
            {
                RuntimeExe = @"D:\Games\GTA VI\Ditto\bin\hustler.exe",
                GameDir = @"D:\Games\GTA VI\game",
                DataDir = @"D:\Games\GTA VI\data",
                CacheDir = @"D:\Games\GTA VI\cache"
            },
            Launch = new LaunchOptions
            {
                Ultrawide = true,
                NoLetterbox = true,
                EnableReShade = true,
                DualSenseHaptics = true,
                DualSenseTriggers = true,
                DualSenseSpeaker = "pad",
                DualSenseSpeakerVolume = 80
            }
        };

        var psi = RuntimeLaunchBuilder.BuildPlayStartInfo(cfg, new Dictionary<string, string>());
        Assert.Equal("0", psi.Environment["LARP_NO_MODS"]);
        Assert.Equal("1", psi.Environment["LARP_ULTRAWIDE"]);
        Assert.Equal("0", psi.Environment["LARP_CUTSCENE_BARS"]);
        Assert.Equal("1", psi.Environment["LARP_NO_LETTERBOX"]);
        Assert.Equal("1", psi.Environment["LARP_RESHADE"]);
        Assert.Equal("pad", psi.Environment["LARP_DS_SPEAKER"]);
        Assert.Equal("80", psi.Environment["LARP_DS_SPEAKER_VOLUME"]);
    }

    [Fact]
    public void AutoSettingsService_RecommendsOptimalProfilesAcrossGpus()
    {
        static SystemSnapshot Snap(string gpu, double vram, double ram, int w, int h) =>
            new("Test CPU", 16, gpu, vram, "621.47", ram, ram - 4, 2, false, 16384, true, false, 100, 100, 0, 0, 0, 0, 0,
                [new DisplayMonitorInfo("DISPLAY1", "Main", w, h, 144, true)], []);

        var rtx4070s = AutoSettingsService.Recommend(Snap("NVIDIA GeForce RTX 4070 SUPER", 11.7, 15.8, 2560, 1440));
        Assert.Equal(PresetCatalog.SeriesXAdvancedId, rtx4070s.PresetId);
        Assert.Equal("dlss", rtx4070s.RecommendedUpscaler);
        Assert.Equal("quality", rtx4070s.RecommendedUpscalerMode);
        Assert.Equal("2x", rtx4070s.RecommendedFrameGen);
        Assert.Equal("dlss", rtx4070s.RecommendedFrameGenerator);
        Assert.Equal("2560x1440", rtx4070s.RecommendedResolution);
        Assert.False(rtx4070s.EnableUltrawide);

        var rtx4090 = AutoSettingsService.Recommend(Snap("NVIDIA GeForce RTX 4090", 24.0, 64.0, 3840, 2160));
        Assert.Equal(PresetCatalog.Ps5ProId, rtx4090.PresetId);
        Assert.Equal("dlss", rtx4090.RecommendedUpscaler);
        Assert.Equal("quality", rtx4090.RecommendedUpscalerMode);
        Assert.Equal("3840x2160", rtx4090.RecommendedResolution);

        var amdUw = AutoSettingsService.Recommend(Snap("AMD Radeon RX 7800 XT", 16.0, 32.0, 3440, 1440));
        Assert.Equal(PresetCatalog.Ps5ProId, amdUw.PresetId);
        Assert.Equal("fsr", amdUw.RecommendedUpscaler);
        Assert.Equal("3440x1440", amdUw.RecommendedResolution);
        Assert.True(amdUw.EnableUltrawide);

        var entry = AutoSettingsService.Recommend(Snap("NVIDIA GeForce RTX 3060", 8.0, 16.0, 2560, 1440));
        Assert.Equal(PresetCatalog.SeriesSId, entry.PresetId);
        Assert.Equal("series-s", entry.ConsoleProfile);
        Assert.Equal("1920x1080", entry.RecommendedResolution);
        Assert.Equal("off", entry.RecommendedFrameGen);

        var tmp = Path.Combine(Path.GetTempPath(), "ditto-xess-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tmp, "xess"));
            File.WriteAllBytes(Path.Combine(tmp, "xess", "libxess_fg.dll"), [1]);
            File.WriteAllBytes(Path.Combine(tmp, "xess", "libxell.dll"), [1]);
            var arc = AutoSettingsService.Recommend(Snap("Intel Arc A770", 16.0, 32.0, 2560, 1440), tmp);
            Assert.Equal("fsr", arc.RecommendedUpscaler);
            Assert.Equal("2x", arc.RecommendedFrameGen);
            Assert.Equal("xess", arc.RecommendedFrameGenerator);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SettingValueFormatter_FormatsEveryCatalogChoiceCleanlyInBothLanguages()
    {
        var rawLeakTokens = new HashSet<string>(StringComparer.Ordinal)
        {
            "default", "off", "on", "auto", "always", "boost",
            "low", "medium", "high", "ultra",
            "quality", "balanced", "performance", "ultra quality", "ultra performance",
            "borderless", "windowed", "dlss", "fsr", "xess", "cas", "rcas", "nis",
            "bilateral3", "nearest", "legacy", "crisp", "max", "raw", "rr_light",
            "1 level down", "2 levels down", "full", "left", "right", "simple"
        };

        foreach (var def in SettingCatalog.All)
        {
            Assert.NotEmpty(def.Choices);
            foreach (var raw in def.Choices)
            {
                var en = SettingValueFormatter.FormatValue(def.Key, raw, isChinese: false);
                var zh = SettingValueFormatter.FormatValue(def.Key, raw, isChinese: true);

                Assert.False(string.IsNullOrWhiteSpace(en), $"EN empty for {def.Key}={raw}");
                Assert.False(string.IsNullOrWhiteSpace(zh), $"ZH empty for {def.Key}={raw}");
                Assert.DoesNotContain("\u2014", en);
                Assert.DoesNotContain("\u2014", zh);

                if (rawLeakTokens.Contains(raw))
                {
                    Assert.NotEqual(raw, zh);
                    Assert.NotEqual(raw, en);
                }
            }
        }

        Assert.Equal("NVIDIA DLSS", SettingValueFormatter.FormatValue("upscaler", "dlss", true));
        Assert.Equal("质量", SettingValueFormatter.FormatValue("upscaler_mode", "quality", true));
        Assert.Equal("Quality", SettingValueFormatter.FormatValue("upscaler_mode", "quality", false));
        Assert.Equal("AMD CAS", SettingValueFormatter.FormatValue("upscaler_sharpener", "cas", true));
        Assert.Equal("无边框全屏", SettingValueFormatter.FormatValue("display_mode", "borderless", true));
        Assert.Equal("M (推荐 · 2代均衡)", SettingValueFormatter.FormatValue("dlss_preset", "M", true));
        Assert.Equal("M (Rec · Gen-2)", SettingValueFormatter.FormatValue("dlss_preset", "M", false));
        Assert.Contains("3840×2400", SettingValueFormatter.FormatValue("resolution", "3840x2400", true));
        Assert.Contains("16:10", SettingValueFormatter.FormatValue("resolution", "3840x2400", true));
        Assert.Equal("16:10", SettingValueFormatter.GetAspectRatioCategory("3840x2400"));
        Assert.Equal("3840x2400", SettingValueFormatter.PickClosestResolutionForAspect("3840x2160", "16:10"));
        Assert.DoesNotContain("A", SettingCatalog.Find("dlss_preset")!.Choices);
        Assert.DoesNotContain("default", SettingCatalog.Find("dlss_preset")!.Choices);
        Assert.Contains("580+", SettingValueFormatter.FormatValue("rr_preset", "default", true));
        Assert.Contains("580+", SettingValueFormatter.FormatValue("rr_preset", "default", false));
        Assert.True(SettingValueFormatter.IsSliderSetting("upscaler_sharpening"));
        Assert.True(SettingValueFormatter.IsSliderSetting("gamma"));
        Assert.True(SettingValueFormatter.IsSliderSetting("first_person_fov"));
        Assert.False(SettingValueFormatter.IsSliderSetting("upscaler"));
    }

    [Fact]
    public void SearchIndexService_SupportsCrossLanguageQueries()
    {
        var popular = SearchIndexService.Search("");
        Assert.NotEmpty(popular);
        Assert.Contains(popular, e => e.PageTag == "system" && e.TargetKey == "runtime_libs");

        // Chinese queries return the right entries regardless of active UI language.
        var zhRr = SearchIndexService.Search("光线重建");
        Assert.Contains(zhRr, e => e.PageTag == "graphics" && e.TargetKey == "ray_reconstruction");

        var zhRt = SearchIndexService.Search("运行库");
        Assert.Contains(zhRt, e => e.PageTag == "system" && e.TargetKey == "runtime_libs");

        var zhUpdate = SearchIndexService.Search("更新");
        Assert.Contains(zhUpdate, e => e.PageTag == "system" && e.TargetKey == "app_updates");

        // English and raw key queries work equally well.
        var enRr = SearchIndexService.Search("ray reconstruction");
        Assert.Contains(enRr, e => e.TargetKey == "ray_reconstruction");

        var rawKey = SearchIndexService.Search("upscaler_sharpening");
        Assert.Contains(rawKey, e => e.TargetKey == "upscaler_sharpening");

        var enFsr = SearchIndexService.Search("fsr");
        Assert.Contains(enFsr, e => e.TargetKey == "upscaler" || e.TargetKey == "runtime_libs");
    }

    [Fact]
    public void RuntimeLibraryService_DetectsBinSubfoldersAndExtractsReleaseDlls()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditto-rt-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var binDir = Path.Combine(root, "bin");
            var exePath = Path.Combine(binDir, "hustler.exe");
            Directory.CreateDirectory(Path.Combine(binDir, "dlss"));
            Directory.CreateDirectory(Path.Combine(binDir, "streamline"));
            File.WriteAllBytes(exePath, [1, 2]);
            File.WriteAllBytes(Path.Combine(binDir, "dlss", "nvngx_dlss.dll"), [1, 2]);
            File.WriteAllBytes(Path.Combine(binDir, "dlss", "nvngx_dlssd.dll"), [1, 2]);
            File.WriteAllBytes(Path.Combine(binDir, "streamline", "sl.interposer.dll"), [1, 2]);
            File.WriteAllBytes(Path.Combine(binDir, "streamline", "sl.common.dll"), [1, 2]);
            File.WriteAllBytes(Path.Combine(binDir, "streamline", "sl.dlss_g.dll"), [1, 2]);
            File.WriteAllBytes(Path.Combine(binDir, "streamline", "sl.reflex.dll"), [1, 2]);

            var statuses = RuntimeLibraryService.InspectAll(exePath);
            Assert.True(statuses.First(s => s.Spec.Id == "dlss").IsInstalled);
            Assert.True(statuses.First(s => s.Spec.Id == "streamline").IsInstalled);
            Assert.False(statuses.First(s => s.Spec.Id == "fsr").IsInstalled);
            Assert.False(statuses.First(s => s.Spec.Id == "xess").IsInstalled);

            // Verify ZIP extraction ignores development/ copies and extracts release DLLs.
            var zipPath = Path.Combine(root, "sdk.zip");
            using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
            {
                var devEntry = zip.CreateEntry("bin/x64/development/libxess_fg.dll");
                using (var s = devEntry.Open()) s.Write([0xDE, 0xAD]);

                var relEntry = zip.CreateEntry("bin/x64/libxess_fg.dll");
                using (var s = relEntry.Open()) s.Write([0x11, 0x22, 0x33]);

                var xellEntry = zip.CreateEntry("bin/x64/libxell.dll");
                using (var s = xellEntry.Open()) s.Write([0x44, 0x55]);
            }

            var xessDir = Path.Combine(binDir, "xess");
            var count = RuntimeLibraryService.ExtractDllsFromZip(zipPath, xessDir, ["libxess_fg.dll", "libxell.dll"]);
            Assert.Equal(2, count);
            Assert.Equal([0x11, 0x22, 0x33], File.ReadAllBytes(Path.Combine(xessDir, "libxess_fg.dll")));

            // Verify SHA-256 helper passes matching hash and rejects wrong hash.
            var hashFile = Path.Combine(xessDir, "libxell.dll");
            var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(hashFile)));
            Assert.True(RuntimeLibraryService.VerifySha256(hashFile, expected));
            Assert.False(RuntimeLibraryService.VerifySha256(hashFile, new string('0', 64)));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UpdateCheckService_ComparesSemanticVersionsCorrectly()
    {
        Assert.True(UpdateCheckService.CompareVersions("v0.3.0", "0.2.0") > 0);
        Assert.Equal(0, UpdateCheckService.CompareVersions("v0.2.0", "0.2.0"));
        Assert.True(UpdateCheckService.CompareVersions("0.10.0", "0.2.0") > 0);
        Assert.True(UpdateCheckService.CompareVersions("0.2.0", "0.2.0-beta.1") > 0);
        Assert.True(UpdateCheckService.CompareVersions("0.1.9", "0.2.0") < 0);
    }

    [Fact]
    public void AutoLanguageDetection_SelectsZhCnOnlyForSimplifiedChinese()
    {
        Assert.Equal("zh-CN", LauncherConfigStore.DetectDefaultLanguage(new System.Globalization.CultureInfo("zh-CN")));
        Assert.Equal("zh-CN", LauncherConfigStore.DetectDefaultLanguage(new System.Globalization.CultureInfo("zh-SG")));
        Assert.Equal("zh-CN", LauncherConfigStore.DetectDefaultLanguage(new System.Globalization.CultureInfo("zh-Hans")));
        Assert.Equal("en-US", LauncherConfigStore.DetectDefaultLanguage(new System.Globalization.CultureInfo("zh-TW")));
        Assert.Equal("en-US", LauncherConfigStore.DetectDefaultLanguage(new System.Globalization.CultureInfo("zh-HK")));
        Assert.Equal("en-US", LauncherConfigStore.DetectDefaultLanguage(new System.Globalization.CultureInfo("en-US")));
        Assert.Equal("en-US", LauncherConfigStore.DetectDefaultLanguage(new System.Globalization.CultureInfo("ja-JP")));
    }

    [Fact]
    public void MigrationImportService_CopiesVodkaAndLmbStandaloneWithoutModifyingSource()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditto-mig-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Mock game directory
            var gameDir = Path.Combine(root, "game");
            Directory.CreateDirectory(gameDir);
            File.WriteAllBytes(Path.Combine(gameDir, RuntimeLaunchBuilder.GameExecutableName), [0x4D, 0x5A]);

            // Mock VODKA install
            var vodkaDir = Path.Combine(root, "vodka-win64");
            var vodkaSaves = Path.Combine(vodkaDir, "data", "7952987A", "saves");
            Directory.CreateDirectory(vodkaSaves);
            File.WriteAllBytes(Path.Combine(vodkaDir, "vodka.exe"), [1]);
            File.WriteAllText(Path.Combine(vodkaDir, "data", "7952987A", "settings.ini"), "[picture]\nresolution = 2560x1440\nupscaler = dlss\nupscaler_mode = quality\n");
            File.WriteAllText(Path.Combine(vodkaDir, "bindings.ini"), "Sensitivity = 0.12\n");
            File.WriteAllBytes(Path.Combine(vodkaSaves, "save1.dat"), [1, 2, 3, 4]);

            // Mock LMB install
            var lmbDir = Path.Combine(root, "larp-more-better");
            var lmbSaves = Path.Combine(lmbDir, "data", "7952987A", "saves");
            Directory.CreateDirectory(lmbSaves);
            File.WriteAllText(Path.Combine(lmbDir, "lmb.toml"), $"""
                [meta]
                console = "series-x"
                game_dir = "{gameDir.Replace("\\", "\\\\")}"

                [display]
                resolution = "1920x1080"
                frame_rate = 60
                hdr = true

                [graphics]
                upscaler = "dlss"
                upscaler_mode = "balanced"
                dlss_preset = "m"
                sharpen_mode = "cas"
                sharpening = 0.25
                ray_reconstruction = true
                rr_raw = true

                [controls.bindings]
                MoveUp = "W"
                Sensitivity = "0.15"

                [raw_block]
                reflection_quality = "ultra"
                """);
            File.WriteAllBytes(Path.Combine(lmbSaves, "slot0.sav"), [9, 8, 7]);

            var detected = MigrationImportService.DetectSiblingSources(root);
            Assert.Equal(2, detected.Count);

            var vodkaSrc = detected.First(s => s.Kind == MigrationSourceKind.Vodka);
            var dittoDataA = Path.Combine(root, "ditto-data-a");
            var bindingsA = Path.Combine(root, "ditto-bindings-a.ini");
            var resA = MigrationImportService.ImportCopyIntoDitto(vodkaSrc, dittoDataA, bindingsA);

            Assert.True(resA.ImportedSettings);
            Assert.Equal(1, resA.ImportedSavesCount);
            Assert.True(resA.ImportedBindings);
            Assert.True(File.Exists(Path.Combine(dittoDataA, "7952987A", "saves", "save1.dat")));
            Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Path.Combine(vodkaSaves, "save1.dat")));
            Assert.Null(new DirectoryInfo(Path.Combine(dittoDataA, "7952987A", "saves")).LinkTarget);

            var lmbSrc = detected.First(s => s.Kind == MigrationSourceKind.Lmb);
            var dittoDataB = Path.Combine(root, "ditto-data-b");
            var bindingsB = Path.Combine(root, "ditto-bindings-b.ini");
            var resB = MigrationImportService.ImportCopyIntoDitto(lmbSrc, dittoDataB, bindingsB);

            Assert.True(resB.ImportedSettings);
            Assert.Equal(1, resB.ImportedSavesCount);
            Assert.True(resB.ImportedBindings);
            Assert.Equal(gameDir, resB.GameDir);
            var converted = SettingsIniStore.Load(resB.TargetSettingsPath);
            Assert.Equal("1920x1080", converted.Get("resolution"));
            Assert.Equal("dlss", converted.Get("upscaler"));
            Assert.Equal("balanced", converted.Get("upscaler_mode"));
            Assert.Equal("M", converted.Get("dlss_preset"));
            Assert.Equal("on", converted.Get("ray_reconstruction"));
            Assert.Equal("on", converted.Get("raw_reflections"));
            Assert.Equal("ultra", converted.Get("reflection_quality"));
            Assert.Contains("MoveUp = W", File.ReadAllText(bindingsB));
            Assert.Equal([9, 8, 7], File.ReadAllBytes(Path.Combine(lmbSaves, "slot0.sav")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GalleryService_ListsImportsAndReadsPngHeaderDimensions()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditto-gal-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var vodkaShots = Path.Combine(root, "vodka-win64", "data", "screenshots");
            var dittoData = Path.Combine(root, "ditto-data");
            Directory.CreateDirectory(vodkaShots);
            // Minimal valid PNG signature + IHDR with 1920x1080
            var fakePng = new byte[24];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(fakePng, 0);
            new byte[] { 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52 }.CopyTo(fakePng, 8);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(fakePng.AsSpan(16, 4), 1920);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(fakePng.AsSpan(20, 4), 1080);
            File.WriteAllBytes(Path.Combine(vodkaShots, "photo-1-1-0.png"), fakePng);

            var imp = GalleryService.ImportFromSiblingDirectories(dittoData, root);
            Assert.Equal(1, imp.CopiedCount);
            var photos = GalleryService.ListPhotos(dittoData);
            Assert.Single(photos);
            Assert.Equal(1920, photos[0].Width);
            Assert.Equal(1080, photos[0].Height);
            Assert.True(GalleryService.DeletePhoto(photos[0].FilePath));
            Assert.Empty(GalleryService.ListPhotos(dittoData));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AchievementService_SyncsMonotonicallyAwardsPlatinumAndResetsWithBackup()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditto-ach-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var lmbDir = Path.Combine(root, "larp-more-better", "data", SaveManagerService.TitleId);
            var dittoData = Path.Combine(root, "ditto-data");
            Directory.CreateDirectory(lmbDir);
            Directory.CreateDirectory(dittoData);

            var txtLines = Enumerable.Range(1, AchievementCatalog.BaseCount).Select(i => $"{i}\t100");
            File.WriteAllText(Path.Combine(lmbDir, "achievements.txt"), string.Join("\n", txtLines));

            var sync = AchievementService.SyncFromExternalAndSaves(dittoData, baseRoot: root);
            Assert.Equal(AchievementCatalog.BaseCount, sync.ImportedNew);

            var snap = AchievementService.BuildSnapshot(dittoData);
            Assert.Equal(AchievementCatalog.BaseCount, snap.UnlockedCount);
            Assert.Equal(AchievementCatalog.TotalGamerscore, snap.GamerscoreEarned);
            Assert.True(snap.PlatinumUnlocked);

            var backup = AchievementService.ResetWithBackup(dittoData);
            Assert.NotNull(backup);
            Assert.True(File.Exists(backup!));
            Assert.Equal(0, AchievementService.BuildSnapshot(dittoData).UnlockedCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RuntimeLaunchBuilder_ResolvesGpuPackVendorArgs()
    {
        Assert.Null(RuntimeLaunchBuilder.ResolveGpuPackVendorArg("NVIDIA GeForce RTX 4070 SUPER"));
        Assert.Equal("nvidia", RuntimeLaunchBuilder.ResolveGpuPackVendorTag("NVIDIA GeForce RTX 4070 SUPER"));
        Assert.Equal("--amd", RuntimeLaunchBuilder.ResolveGpuPackVendorArg("AMD Radeon RX 7900 XTX"));
        Assert.Equal("amd", RuntimeLaunchBuilder.ResolveGpuPackVendorTag("AMD Radeon RX 7900 XTX"));
        Assert.Equal("--other", RuntimeLaunchBuilder.ResolveGpuPackVendorArg("Intel Arc B580"));
        Assert.Equal("other", RuntimeLaunchBuilder.ResolveGpuPackVendorTag("Intel Arc B580"));
        Assert.Null(RuntimeLaunchBuilder.ResolveGpuPackVendorArg(null));
    }

    [Fact]
    public async Task RuntimeLaunchBuilder_ExtractsRenderPipelinesGzAtomically()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ditto-gz-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var payload = System.Text.Encoding.ASCII.GetBytes("VICPSOS1-test-payload-1234567890");
            var gzPath = Path.Combine(dir, "render.pipelines.gz");
            await using (var fs = File.Create(gzPath))
            await using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Optimal))
            {
                await gz.WriteAsync(payload);
            }

            var ok = await RuntimeLaunchBuilder.EnsurePipelinesFileExtractedAsync(dir);
            Assert.True(ok);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dir, "render.pipelines")));
            Assert.False(File.Exists(Path.Combine(dir, "render.pipelines.tmp")));

            // Idempotent when already extracted
            Assert.True(await RuntimeLaunchBuilder.EnsurePipelinesFileExtractedAsync(dir));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RuntimeLaunchBuilder_DetectsLegacyRenderPackProgramCount()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ditto-pack-hdr-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var legacy = Path.Combine(dir, "legacy.pack");
            var modern = Path.Combine(dir, "modern.pack");
            var invalid = Path.Combine(dir, "invalid.pack");

            static void WritePackHeader(string path, ReadOnlySpan<byte> magic, ulong count)
            {
                var buf = new byte[16];
                magic.CopyTo(buf);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), count);
                File.WriteAllBytes(path, buf);
            }

            WritePackHeader(legacy, "HUSTLER2"u8, 27_997);
            WritePackHeader(modern, "HUSTLER2"u8, 38_088);
            WritePackHeader(invalid, "BADMAGIC"u8, 1_000);

            Assert.Equal(27_997UL, RuntimeLaunchBuilder.ReadRenderPackProgramCount(legacy));
            Assert.True(RuntimeLaunchBuilder.IsLegacyRenderPack(legacy));

            Assert.Equal(38_088UL, RuntimeLaunchBuilder.ReadRenderPackProgramCount(modern));
            Assert.False(RuntimeLaunchBuilder.IsLegacyRenderPack(modern));

            Assert.Null(RuntimeLaunchBuilder.ReadRenderPackProgramCount(invalid));
            Assert.False(RuntimeLaunchBuilder.IsLegacyRenderPack(invalid));
            Assert.Null(RuntimeLaunchBuilder.ReadRenderPackProgramCount(Path.Combine(dir, "missing.pack")));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void UpdateCheckService_ExtractsLocalizedChangelogAndCleansMarkdown()
    {
        const string notes =
            "**Ditto v0.7.2** fixes capture.\n\n" +
            "### What's New\n" +
            "- **Photo Mode**: Fixed `TakeScreenshotResult`.\n\n" +
            "---\n\n" +
            "### 更新内容 (简体中文)\n" +
            "- **拍照模式**：修复 `TakeScreenshotResult`。\n";

        var en = UpdateCheckService.ExtractLocalizedChangelog(notes, isChinese: false);
        Assert.Contains("Ditto v0.7.2 fixes capture.", en);
        Assert.Contains("• Photo Mode: Fixed TakeScreenshotResult.", en);
        Assert.DoesNotContain("拍照模式", en);
        Assert.DoesNotContain("**", en);
        Assert.DoesNotContain("`", en);

        var zh = UpdateCheckService.ExtractLocalizedChangelog(notes, isChinese: true);
        Assert.Contains("• 拍照模式：修复 TakeScreenshotResult。", zh);
        Assert.DoesNotContain("What's New", zh);
        Assert.DoesNotContain("**", zh);

        var single = UpdateCheckService.ExtractLocalizedChangelog("- Single language note", isChinese: true);
        Assert.Equal("• Single language note", single);
    }

    [Fact]
    public void UpdateCheckService_ParsesSha256SumsAndBuildsSafeApplyScript()
    {
        const string sums =
            "2126B6B47C8E0CB084943334F07C50CE6218115816F753E9D64585675AEF6B1C  Ditto-v0.7.1-win-x64.zip\n" +
            "dfb127a523035f4473356ad5ab8ce3bf7c6287c4072bce27de64f1ef4ba78220  core/hustler_game.dll\n";

        Assert.Equal(
            "2126b6b47c8e0cb084943334f07c50ce6218115816f753e9d64585675aef6b1c",
            UpdateCheckService.ParseExpectedSha256(sums, "Ditto-v0.7.1-win-x64.zip"));
        Assert.Null(UpdateCheckService.ParseExpectedSha256(sums, "missing.zip"));

        var script = UpdateCheckService.BuildApplyUpdateScript(
            1234,
            @"C:\Temp\DittoUpdate\extracted",
            @"D:\Ditto",
            @"D:\Games\GTA VI\hustler-by-cointoss\bin",
            @"C:\Temp\DittoUpdate");

        Assert.Contains("core\\render.pack", script);
        Assert.Contains("core\\hustler.exe", script);
        Assert.Contains("ditto-portable.txt", script);
        Assert.Contains("core\\dlss\\", script);
        Assert.Contains("hustler_game.dll", script);
        Assert.Contains("Ditto.exe", script);

        // User config, bindings, saves preservation and timeout abort
        Assert.Contains("'settings.ini'", script);
        Assert.Contains("'bindings.ini'", script);
        Assert.Contains("'core\\bindings.ini'", script);
        Assert.Contains("'core\\settings.ini'", script);
        Assert.Contains("'saves\\'", script);
        Assert.Contains("'core\\saves\\'", script);
        Assert.Contains("if (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)", script);
        Assert.Contains("exit 1", script);
    }

    [Fact]
    public void UpdateCheckService_BuildApplyScriptStartInfo_UsesArgumentList()
    {
        var scriptPath = @"C:\Temp\Ditto Update\my ""quoted"" dir\apply-update.ps1";
        var psi = UpdateCheckService.BuildApplyScriptStartInfo(scriptPath);

        Assert.Equal("powershell.exe", psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.True(psi.CreateNoWindow);
        Assert.True(string.IsNullOrEmpty(psi.Arguments));
        Assert.Equal(
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", scriptPath],
            psi.ArgumentList);
    }

    [Fact]
    public async Task UpdateCheckService_DownloadAndStage_FailsClosedOnChecksumErrorsAndCleansStageDir()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditto-upd-test-" + Guid.NewGuid().ToString("N"));
        var installDir = Path.Combine(root, "install");
        var tempBase = Path.Combine(root, "temp");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(tempBase);

        try
        {
            var zipBytes = CreateZipBytes(("Ditto.exe", "fake-exe"));
            var actualHash = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
            var wrongHash = new string('a', 64);
            if (wrongHash == actualHash) wrongHash = new string('b', 64);

            // 1. Missing Sha256AssetDownloadUrl fails closed
            var missingUrlUpdate = new UpdateCheckResult(
                UpdateCheckStatus.UpdateAvailable, "0.7.3", "v0.7.4", "v0.7.4", null,
                "https://example.invalid/release", "Ditto-v0.7.4.zip", "https://example.invalid/Ditto-v0.7.4.zip",
                null, Sha256AssetDownloadUrl: null);
            using var missingUrlClient = new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UpdateCheckService.DownloadAndStageUpdateAsync(missingUrlUpdate, installDir, null, null, missingUrlClient, tempBase));
            Assert.False(Directory.Exists(Path.Combine(tempBase, "DittoUpdate")));

            // 2. SHA256SUMS.txt download failure throws InvalidDataException and cleans staging directory
            var withSumsUpdate = missingUrlUpdate with { Sha256AssetDownloadUrl = "https://example.invalid/SHA256SUMS.txt" };
            using var failedSumsClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith(".zip", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UpdateCheckService.DownloadAndStageUpdateAsync(withSumsUpdate, installDir, null, null, failedSumsClient, tempBase));
            Assert.Empty(Directory.GetDirectories(Path.Combine(tempBase, "DittoUpdate")));

            // 3. Missing asset entry in SHA256SUMS.txt throws InvalidDataException and cleans staging directory
            using var missingEntryClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith(".zip", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{actualHash}  other-file.zip\n") };
            }));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UpdateCheckService.DownloadAndStageUpdateAsync(withSumsUpdate, installDir, null, null, missingEntryClient, tempBase));
            Assert.Empty(Directory.GetDirectories(Path.Combine(tempBase, "DittoUpdate")));

            // 4. Hash mismatch throws InvalidDataException and cleans staging directory
            using var mismatchClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith(".zip", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{wrongHash}  Ditto-v0.7.4.zip\n") };
            }));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UpdateCheckService.DownloadAndStageUpdateAsync(withSumsUpdate, installDir, null, null, mismatchClient, tempBase));
            Assert.Empty(Directory.GetDirectories(Path.Combine(tempBase, "DittoUpdate")));

            // 5. Valid checksum succeeds and uses randomized staging directories
            using var validClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith(".zip", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{actualHash}  Ditto-v0.7.4.zip\n") };
            }));
            var staged1 = await UpdateCheckService.DownloadAndStageUpdateAsync(withSumsUpdate, installDir, null, null, validClient, tempBase);
            var staged2 = await UpdateCheckService.DownloadAndStageUpdateAsync(withSumsUpdate, installDir, null, null, validClient, tempBase);

            Assert.True(staged1.CanApplyInPlace);
            Assert.NotNull(staged1.ScriptPath);
            Assert.True(File.Exists(staged1.ScriptPath));
            Assert.NotEqual(Path.GetDirectoryName(staged1.ZipPath), Path.GetDirectoryName(staged2.ZipPath));
            Assert.StartsWith("v0.7.4-", Path.GetFileName(Path.GetDirectoryName(staged1.ZipPath)!), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UpdateCheckService_ExtractZipSafely_RejectsZipSlipSymlinksAndOversizedPayloadsBeforeWriting()
    {
        var root = Path.Combine(Path.GetTempPath(), "ditto-zip-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            // 1. Zip-Slip ../ traversal must fail before any file writes (even earlier benign entries)
            var traversalZip = Path.Combine(root, "traversal.zip");
            File.WriteAllBytes(traversalZip, CreateZipBytes(("benign.txt", "ok"), ("../evil.txt", "pwned")));
            var traversalOut = Path.Combine(root, "out-traversal");
            Assert.Throws<InvalidDataException>(() => UpdateCheckService.ExtractZipSafely(traversalZip, traversalOut));
            Assert.False(Directory.Exists(traversalOut));
            Assert.False(File.Exists(Path.Combine(root, "evil.txt")));

            // 2. Backslash traversal ..\ must also fail on all platforms
            var backslashZip = Path.Combine(root, "backslash.zip");
            File.WriteAllBytes(backslashZip, CreateZipBytes(("benign.txt", "ok"), (@"sub\..\..\evil2.txt", "pwned")));
            var backslashOut = Path.Combine(root, "out-backslash");
            Assert.Throws<InvalidDataException>(() => UpdateCheckService.ExtractZipSafely(backslashZip, backslashOut));
            Assert.False(Directory.Exists(backslashOut));

            // 3. Unix symlink entry must fail before writing any files
            var unixSymlinkZip = Path.Combine(root, "unix-symlink.zip");
            WriteZipWithAttributes(unixSymlinkZip, [
                ("benign.txt", "ok", 0),
                ("link.txt", "/etc/passwd", unchecked((int)(0xA1FFu << 16)))
            ]);
            var unixSymlinkOut = Path.Combine(root, "out-unix-symlink");
            Assert.Throws<InvalidDataException>(() => UpdateCheckService.ExtractZipSafely(unixSymlinkZip, unixSymlinkOut));
            Assert.False(Directory.Exists(unixSymlinkOut));

            // 4. Windows reparse point entry must fail before writing any files
            var winReparseZip = Path.Combine(root, "win-reparse.zip");
            WriteZipWithAttributes(winReparseZip, [
                ("benign.txt", "ok", 0),
                ("reparse.txt", "target", (int)FileAttributes.ReparsePoint)
            ]);
            var winReparseOut = Path.Combine(root, "out-win-reparse");
            Assert.Throws<InvalidDataException>(() => UpdateCheckService.ExtractZipSafely(winReparseZip, winReparseOut));
            Assert.False(Directory.Exists(winReparseOut));

            // 5. Oversized uncompressed payload must fail before writing any files
            var oversizedZip = Path.Combine(root, "oversized.zip");
            File.WriteAllBytes(oversizedZip, CreateZipBytes(("a.bin", new string('x', 60)), ("b.bin", new string('y', 60))));
            var oversizedOut = Path.Combine(root, "out-oversized");
            Assert.Throws<InvalidDataException>(() =>
                UpdateCheckService.ExtractZipSafely(oversizedZip, oversizedOut, maxEntries: 10, maxTotalUncompressedBytes: 100));
            Assert.False(Directory.Exists(oversizedOut));

            // 6. Excessive entry count must fail before writing any files
            var tooManyOut = Path.Combine(root, "out-toomany");
            Assert.Throws<InvalidDataException>(() =>
                UpdateCheckService.ExtractZipSafely(oversizedZip, tooManyOut, maxEntries: 1, maxTotalUncompressedBytes: 1024));
            Assert.False(Directory.Exists(tooManyOut));

            // 7. Benign archive extracts cleanly
            var validZip = Path.Combine(root, "valid.zip");
            File.WriteAllBytes(validZip, CreateZipBytes(("Ditto.exe", "bin"), ("core/hustler_game.dll", "dll")));
            var validOut = Path.Combine(root, "out-valid");
            UpdateCheckService.ExtractZipSafely(validZip, validOut);
            Assert.Equal("bin", File.ReadAllText(Path.Combine(validOut, "Ditto.exe")));
            Assert.Equal("dll", File.ReadAllText(Path.Combine(validOut, "core", "hustler_game.dll")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateCheckService_DownloadAssetAsync_DisposesStreamBeforeMoveAcrossRepeatedRuns()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ditto-dl-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var payload1 = Encoding.UTF8.GetBytes("first-download-payload");
            var payload2 = Encoding.UTF8.GetBytes("second-download-payload-overwritten");
            var call = 0;

            using var client = new HttpClient(new StubHttpMessageHandler(_ =>
            {
                var bytes = Interlocked.Increment(ref call) == 1 ? payload1 : payload2;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }));

            var path1 = await UpdateCheckService.DownloadAssetAsync("https://example.invalid/asset.zip", "Ditto.zip", dir, client);
            Assert.Equal(payload1, File.ReadAllBytes(path1));
            Assert.False(File.Exists(path1 + ".tmp"));

            // Repeated run overwrites existing destination without IOException or lingering .tmp
            var path2 = await UpdateCheckService.DownloadAssetAsync("https://example.invalid/asset.zip", "Ditto.zip", dir, client);
            Assert.Equal(path1, path2);
            Assert.Equal(payload2, File.ReadAllBytes(path2));
            Assert.False(File.Exists(path2 + ".tmp"));

            // Exclusive open succeeds immediately, confirming stream is fully disposed
            using var exclusive = new FileStream(path2, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(payload2.Length, exclusive.Length);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static byte[] CreateZipBytes(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static void WriteZipWithAttributes(string zipPath, (string Name, string Content, int ExternalAttributes)[] entries)
    {
        using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (name, content, externalAttributes) in entries)
        {
            var entry = archive.CreateEntry(name);
            entry.ExternalAttributes = externalAttributes;
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    [Fact]
    public async Task ProcessLogPump_SerializesConcurrentStdoutAndStderrWrites()
    {
        const int linesPerStream = 200;
        using var stdout = new AsyncDelayedLineReader("stdout", linesPerStream);
        using var stderr = new AsyncDelayedLineReader("stderr", linesPerStream);

        using var backing = new SlowAsyncMemoryStream();
        await using var writer = new StreamWriter(backing, new System.Text.UTF8Encoding(false), bufferSize: 1024, leaveOpen: true)
        {
            AutoFlush = true
        };

        var callbackLines = new System.Collections.Concurrent.ConcurrentBag<string>();
        IOException? writeError = null;

        await ProcessLogPump.PumpStreamsAsync(
            stdout,
            stderr,
            writer,
            onLine: line => callbackLines.Add(line),
            onWriteError: ex => writeError = ex);

        Assert.Null(writeError);

        backing.Position = 0;
        using var reader = new StreamReader(backing, System.Text.Encoding.UTF8);
        var writtenLines = new List<string>();
        while (await reader.ReadLineAsync() is { } line)
        {
            writtenLines.Add(line);
        }

        Assert.Equal(linesPerStream * 2, writtenLines.Count);
        Assert.Equal(linesPerStream * 2, callbackLines.Count);

        var writtenSet = writtenLines.ToHashSet(StringComparer.Ordinal);
        var callbackSet = callbackLines.ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < linesPerStream; i++)
        {
            Assert.Contains($"stdout-{i}", writtenSet);
            Assert.Contains($"stderr-{i}", writtenSet);
            Assert.Contains($"stdout-{i}", callbackSet);
            Assert.Contains($"stderr-{i}", callbackSet);
        }
    }

    [Fact]
    public async Task ProcessLogPump_ContinuesDrainingStreamsOnWriterIoExceptionAndNullWriter()
    {
        using var stdout = new AsyncDelayedLineReader("out", 25);
        using var stderr = new AsyncDelayedLineReader("err", 25);
        using var failingWriter = new FailingTextWriter(failAfterWrites: 3);

        var callbackLines = new System.Collections.Concurrent.ConcurrentBag<string>();
        var errorCount = 0;

        await ProcessLogPump.PumpStreamsAsync(
            stdout,
            stderr,
            failingWriter,
            onLine: line => callbackLines.Add(line),
            onWriteError: _ => Interlocked.Increment(ref errorCount));

        Assert.Equal(1, errorCount);
        Assert.Equal(50, callbackLines.Count);

        using var stdout2 = new StringReader("a\nb\n");
        using var stderr2 = new StringReader("c\nd\n");
        var nullWriterLines = new System.Collections.Concurrent.ConcurrentBag<string>();

        await ProcessLogPump.PumpStreamsAsync(stdout2, stderr2, writer: null, onLine: line => nullWriterLines.Add(line));
        Assert.Equal(4, nullWriterLines.Count);
    }

    private sealed class AsyncDelayedLineReader(string prefix, int count) : TextReader
    {
        private int _index;

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var current = Interlocked.Increment(ref _index) - 1;
            if (current >= count) return null;
            await Task.Yield();
            return $"{prefix}-{current}";
        }
    }

    private sealed class SlowAsyncMemoryStream : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            await base.WriteAsync(buffer, cancellationToken);
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            await base.FlushAsync(cancellationToken);
        }
    }

    private sealed class FailingTextWriter(int failAfterWrites) : TextWriter
    {
        private int _writes;

        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _writes) > failAfterWrites)
            {
                throw new IOException("Simulated disk full error.");
            }

            return Task.CompletedTask;
        }
    }
}

public sealed class SaveManagerServiceTests
{
    [Fact]
    public void RestoreBackup_RemovesStaleNestedSubdirectoriesAndHandlesReadOnlyEntries()
    {
        var root = CreateTempRoot("restore-nested");
        try
        {
            var dataDir = Path.Combine(root, "data");
            var savesDir = SaveManagerService.GetSavesDirectory(dataDir);
            var titleDir = SaveManagerService.GetTitleDataDirectory(dataDir);

            // Live saves contain nested SARC*, newer v3 slot, top-level file, and read-only entries.
            var staleSarcDir = Path.Combine(savesDir, "SARC0001", "v2");
            var staleSarcFile = WriteFile(Path.Combine(staleSarcDir, "stale.sav"), "stale-sarc");
            var newerSlotFile = WriteFile(Path.Combine(savesDir, "player1", "default", "slot~abcd", "v3", "save.dat"), "v3-live");
            var topLevelFile = WriteFile(Path.Combine(savesDir, "legacy.dat"), "legacy");

            File.SetAttributes(staleSarcFile, File.GetAttributes(staleSarcFile) | FileAttributes.ReadOnly);
            File.SetAttributes(staleSarcDir, File.GetAttributes(staleSarcDir) | FileAttributes.ReadOnly);
            File.SetAttributes(topLevelFile, File.GetAttributes(topLevelFile) | FileAttributes.ReadOnly);

            // Backup contains only older v1 slot.
            var backupDir = Path.Combine(root, "backup-v1");
            WriteFile(Path.Combine(backupDir, "player1", "default", "slot~abcd", "v1", "save.dat"), "v1-restored");

            var safetyBackup = SaveManagerService.RestoreBackup(dataDir, backupDir);

            Assert.True(Directory.Exists(savesDir));
            Assert.False(Directory.Exists(Path.Combine(savesDir, "SARC0001")));
            Assert.False(Directory.Exists(Path.Combine(savesDir, "player1", "default", "slot~abcd", "v3")));
            Assert.False(File.Exists(topLevelFile));

            var restoredPath = Path.Combine(savesDir, "player1", "default", "slot~abcd", "v1", "save.dat");
            Assert.True(File.Exists(restoredPath));
            Assert.Equal("v1-restored", File.ReadAllText(restoredPath));

            // Pre-restore safety backup preserves the previous nested live saves.
            Assert.StartsWith("saves-backup-pre-restore-", safetyBackup.Name, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(safetyBackup.FullPath, "SARC0001", "v2", "stale.sav")));
            Assert.True(File.Exists(Path.Combine(safetyBackup.FullPath, "player1", "default", "slot~abcd", "v3", "save.dat")));
            Assert.Equal("v3-live", File.ReadAllText(Path.Combine(safetyBackup.FullPath, "player1", "default", "slot~abcd", "v3", "save.dat")));

            // Temporary staging directory must be cleaned up.
            Assert.Empty(Directory.EnumerateDirectories(titleDir, ".restore-stage-*"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void RestoreBackup_EmptyBackupClearsSavesAndPreservesSavesDirectory()
    {
        var root = CreateTempRoot("restore-empty");
        try
        {
            var dataDir = Path.Combine(root, "data");
            var savesDir = SaveManagerService.GetSavesDirectory(dataDir);
            var titleDir = SaveManagerService.GetTitleDataDirectory(dataDir);

            WriteFile(Path.Combine(savesDir, "player1", "cfg", "slot~1", "v1", "save.dat"), "live");
            var emptyBackup = Path.Combine(root, "empty-backup");
            Directory.CreateDirectory(emptyBackup);

            var safetyBackup = SaveManagerService.RestoreBackup(dataDir, emptyBackup);

            Assert.True(Directory.Exists(savesDir));
            Assert.Empty(Directory.EnumerateFileSystemEntries(savesDir));
            Assert.True(File.Exists(Path.Combine(safetyBackup.FullPath, "player1", "cfg", "slot~1", "v1", "save.dat")));
            Assert.Empty(Directory.EnumerateDirectories(titleDir, ".restore-stage-*"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void RestoreBackup_RejectsBackupEqualToOrInsideSavesDirWithoutModifyingSaves()
    {
        var root = CreateTempRoot("restore-invalid-path");
        try
        {
            var dataDir = Path.Combine(root, "data");
            var savesDir = SaveManagerService.GetSavesDirectory(dataDir);
            var titleDir = SaveManagerService.GetTitleDataDirectory(dataDir);
            var nestedDir = Path.Combine(savesDir, "player1", "slot~1");
            var liveFile = WriteFile(Path.Combine(nestedDir, "v1", "save.dat"), "keep-me");

            Assert.Throws<ArgumentException>(() => SaveManagerService.RestoreBackup(dataDir, savesDir));
            Assert.Throws<ArgumentException>(() => SaveManagerService.RestoreBackup(dataDir, nestedDir));

            Assert.Equal("keep-me", File.ReadAllText(liveFile));
            Assert.Empty(Directory.EnumerateDirectories(titleDir, "saves-backup-pre-restore-*"));
            Assert.Empty(Directory.EnumerateDirectories(titleDir, ".restore-stage-*"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void RestoreBackup_FailureDuringStagingLeavesLiveSavesUntouchedAndCleansStaging()
    {
        var root = CreateTempRoot("restore-stage-fail");
        try
        {
            var dataDir = Path.Combine(root, "data");
            var savesDir = SaveManagerService.GetSavesDirectory(dataDir);
            var titleDir = SaveManagerService.GetTitleDataDirectory(dataDir);
            var liveFile = WriteFile(Path.Combine(savesDir, "SARC0001", "v2", "save.dat"), "live-original");

            var backupDir = Path.Combine(root, "backup-src");
            WriteFile(Path.Combine(backupDir, "v1", "save.dat"), "backup-v1");

            var ex = Assert.Throws<IOException>(() =>
                SaveManagerService.RestoreBackup(dataDir, backupDir, (src, dst) =>
                {
                    Directory.CreateDirectory(dst);
                    File.WriteAllText(Path.Combine(dst, "partial.tmp"), "partial");
                    throw new IOException("Simulated staging read failure.");
                }));

            Assert.Contains("Simulated staging read failure", ex.Message);
            Assert.True(File.Exists(liveFile));
            Assert.Equal("live-original", File.ReadAllText(liveFile));
            Assert.Empty(Directory.EnumerateDirectories(titleDir, ".restore-stage-*"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void RestoreBackup_FailureDuringPopulateRollsBackFromSafetyBackupAndCleansStaging()
    {
        var root = CreateTempRoot("restore-rollback");
        try
        {
            var dataDir = Path.Combine(root, "data");
            var savesDir = SaveManagerService.GetSavesDirectory(dataDir);
            var titleDir = SaveManagerService.GetTitleDataDirectory(dataDir);

            var liveSarc = WriteFile(Path.Combine(savesDir, "SARC0001", "v2", "slot.sav"), "live-sarc");
            var liveSlot = WriteFile(Path.Combine(savesDir, "player1", "default", "slot~a", "v2", "save.dat"), "live-v2");

            var backupDir = Path.Combine(root, "backup-v1");
            WriteFile(Path.Combine(backupDir, "player1", "default", "slot~a", "v1", "save.dat"), "backup-v1");

            var callCount = 0;
            var ex = Assert.Throws<IOException>(() =>
                SaveManagerService.RestoreBackup(dataDir, backupDir, (src, dst) =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        // Staging succeeds.
                        CopyDirectoryHelper(src, dst);
                        return;
                    }

                    // Populate fails partway after writing a partial file into savesDir.
                    Directory.CreateDirectory(Path.Combine(dst, "partial-dir"));
                    File.WriteAllText(Path.Combine(dst, "partial-dir", "corrupt.dat"), "partial");
                    throw new IOException("Simulated populate write failure.");
                }));

            Assert.Contains("Simulated populate write failure", ex.Message);
            Assert.Equal(2, callCount);

            // Live saves must be rolled back to exact pre-restore contents.
            Assert.True(File.Exists(liveSarc));
            Assert.Equal("live-sarc", File.ReadAllText(liveSarc));
            Assert.True(File.Exists(liveSlot));
            Assert.Equal("live-v2", File.ReadAllText(liveSlot));
            Assert.False(Directory.Exists(Path.Combine(savesDir, "partial-dir")));
            Assert.False(Directory.Exists(Path.Combine(savesDir, "player1", "default", "slot~a", "v1")));

            // Temporary staging directory must be cleaned up.
            Assert.Empty(Directory.EnumerateDirectories(titleDir, ".restore-stage-*"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void RestoreBackup_PreservesSymlinkTargetWhenClearingSavesDir()
    {
        var root = CreateTempRoot("restore-symlink");
        try
        {
            var dataDir = Path.Combine(root, "data");
            var titleDir = SaveManagerService.GetTitleDataDirectory(dataDir);
            var savesDir = SaveManagerService.GetSavesDirectory(dataDir);
            var targetDir = Path.Combine(root, "shared-target");
            Directory.CreateDirectory(titleDir);
            Directory.CreateDirectory(targetDir);

            try
            {
                Directory.CreateSymbolicLink(savesDir, targetDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Skip symlink assertion on Windows environments without symlink privileges.
                return;
            }

            WriteFile(Path.Combine(targetDir, "SARC0001", "v2", "stale.sav"), "stale");
            var backupDir = Path.Combine(root, "backup-v1");
            WriteFile(Path.Combine(backupDir, "player1", "v1", "save.dat"), "restored");

            SaveManagerService.RestoreBackup(dataDir, backupDir);

            Assert.Equal(targetDir, SaveManagerService.GetLinkTarget(savesDir));
            Assert.False(Directory.Exists(Path.Combine(targetDir, "SARC0001")));
            Assert.Equal("restored", File.ReadAllText(Path.Combine(targetDir, "player1", "v1", "save.dat")));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void ListSaves_ReturnsNestedSaveFilesWithRelativePaths()
    {
        var root = CreateTempRoot("list-saves");
        try
        {
            var dataDir = Path.Combine(root, "data");
            var savesDir = SaveManagerService.GetSavesDirectory(dataDir);

            var olderFile = WriteFile(Path.Combine(savesDir, "player1", "default", "slot~1a2b", "v1", "save.bin"), "old");
            var newerFile = WriteFile(Path.Combine(savesDir, "SARC0001", "meta.dat"), "new-meta");
            var topFile = WriteFile(Path.Combine(savesDir, "profile.dat"), "top");

            var t1 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
            var t2 = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);
            var t3 = new DateTime(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(olderFile, t1);
            File.SetLastWriteTimeUtc(topFile, t2);
            File.SetLastWriteTimeUtc(newerFile, t3);

            var saves = SaveManagerService.ListSaves(dataDir);

            Assert.Equal(3, saves.Count);
            Assert.Equal(Path.GetRelativePath(savesDir, newerFile), saves[0].FileName);
            Assert.Equal("profile.dat", saves[1].FileName);
            Assert.Equal(Path.GetRelativePath(savesDir, olderFile), saves[2].FileName);
            Assert.Equal(newerFile, saves[0].FullPath);
            Assert.Equal(olderFile, saves[2].FullPath);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void DiscoverSiblingSaveFolders_CountsNestedSavesAndReportsLatestTimestamp()
    {
        var root = CreateTempRoot("discover-sibling");
        try
        {
            var gameDir = Path.Combine(root, "game");
            Directory.CreateDirectory(gameDir);

            var sharedSaves = Path.Combine(root, "shared-saves", "saves");
            var f1 = WriteFile(Path.Combine(sharedSaves, "player1", "default", "slot~1", "v1", "a.bin"), "a");
            var f2 = WriteFile(Path.Combine(sharedSaves, "player1", "default", "slot~1", "v2", "b.bin"), "bb");

            var tOld = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc);
            var tNew = new DateTime(2026, 2, 5, 12, 30, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(f1, tOld);
            File.SetLastWriteTimeUtc(f2, tNew);

            var vodkaSaves = Path.Combine(root, "vodka-win64", "data", SaveManagerService.TitleId, "saves");
            WriteFile(Path.Combine(vodkaSaves, "SARC0001", "v1", "c.bin"), "ccc");

            var config = new LauncherConfig
            {
                Paths = new LauncherPaths { GameDir = gameDir }
            };

            var discovered = SaveManagerService.DiscoverSiblingSaveFolders(config);

            var shared = Assert.Single(discovered, d => string.Equals(d.SavesPath, sharedSaves, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Shared saves", shared.Label);
            Assert.Equal(2, shared.FileCount);
            Assert.NotNull(shared.LatestWrite);
            Assert.Equal(new DateTimeOffset(tNew), shared.LatestWrite!.Value.ToUniversalTime());

            var vodka = Assert.Single(discovered, d => string.Equals(d.SavesPath, vodkaSaves, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("VODKA", vodka.Label);
            Assert.Equal(1, vodka.FileCount);
            Assert.NotNull(vodka.LatestWrite);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static string CreateTempRoot(string suffix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ditto-save-test-{suffix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static void CopyDirectoryHelper(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectoryHelper(sub, Path.Combine(destinationDir, Path.GetFileName(sub)));
        }
    }

    private static void DeleteTempRoot(string root)
    {
        if (!Directory.Exists(root)) return;

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
            }
            catch
            {
                // Ignore best-effort cleanup errors.
            }
        }

        Directory.Delete(root, recursive: true);
    }
}
