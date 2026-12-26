using Ditto.Core.Localization;

namespace Ditto.Core.Services;

public sealed record SearchEntry(
    string Id,
    string PageTag,
    string TargetKey,
    string IconGlyph,
    string TitleEn,
    string TitleZh,
    string CategoryEn,
    string CategoryZh,
    string SearchCorpus)
{
    public string GetTitle(bool isChinese) => isChinese ? TitleZh : TitleEn;
    public string GetCategory(bool isChinese) => isChinese ? CategoryZh : CategoryEn;
}

public static class SearchIndexService
{
    private static readonly Lazy<IReadOnlyList<SearchEntry>> IndexLazy = new(BuildIndex);
    private static readonly string[] PopularIds =
    [
        "preset_strip",
        "set_upscaler",
        "set_frame_generation",
        "set_ray_reconstruction",
        "set_resolution",
        "system_runtime_libs",
        "system_updates",
        "settings_paths"
    ];

    private static readonly Dictionary<string, string> ExtraAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["upscaler"] = "dlss fsr taau 超分 超分辨率 缩放 upscaling",
        ["upscaler_mode"] = "quality balanced performance dlaa native 质量 平衡 性能 超分档位",
        ["dlss_preset"] = "dlss sr preset transformer cnn m l k j e 预设",
        ["upscaler_sharpener"] = "rcas cas nis sharpen 锐化 滤镜",
        ["upscaler_sharpening"] = "sharpen strength slider 锐化强度",
        ["taa"] = "anti aliasing antialiasing 抗锯齿",
        ["frame_generation"] = "fg framegen mfg 2x 3x 4x 插帧 帧生成",
        ["frame_generator"] = "dlss fsr xess skodar 帧生成后端",
        ["reflex"] = "latency boost low latency 低延迟",
        ["frame_warp"] = "reflex 2 latewarp 帧扭曲",
        ["ray_reconstruction"] = "rr dlss-rr denoiser 光线重建 光追降噪",
        ["rr_preset"] = "rr preset d e f 光线重建预设",
        ["rr_hit_filter"] = "bilateral nearest hit filter 命中距离 滤波",
        ["raw_reflections"] = "beer rr raw reflection 原始反射",
        ["full_reflections"] = "full detail reflection water glass 全细节反射",
        ["rt_reflections"] = "ray tracing reflection crisp max 光追反射",
        ["neural_rendering"] = "dlss 5 nr neural 神经渲染",
        ["neural_rendering_scale"] = "dlss 5 nr scale 神经渲染比例",
        ["texture_detail"] = "mip vram full half 纹理细节 显存",
        ["draw_scale"] = "lod distance draw distance 绘制距离",
        ["crowd_density"] = "pedestrian npcs 行人密度 人群",
        ["traffic_density"] = "cars vehicles 车流密度 车辆",
        ["motion_blur"] = "blur 动态模糊",
        ["motion_blur_scale"] = "blur strength 动态模糊强度",
        ["depth_of_field"] = "dof 景深",
        ["vignette"] = "corner dark 暗角",
        ["color_filter"] = "yellow tint filter 去黄滤镜 色彩",
        ["resolution"] = "1080p 1440p 4k 4k+ 2k 2.5k 2.8k 5k 16:9 16:10 21:9 32:9 3840x2400 2560x1600 5120x2160 aspect ratio 宽高比 比例 分辨率 输出",
        ["display_mode"] = "borderless fullscreen windowed 全屏 无边框 窗口",
        ["hdr"] = "hdr10 bt2020 pq 高动态范围",
        ["frame_rate"] = "fps cap limit 帧率上限 锁帧",
        ["gamma"] = "brightness 伽马 亮度",
        ["frame_pacing"] = "smooth stutter 帧节奏 流畅",
        ["panel_scale"] = "f9 overlay scale 面板缩放",
        ["panel_side"] = "f9 corner left right 面板位置",
        ["perf_overlay"] = "f9 stats overlay 性能面板 监控",
        ["perf_alerts"] = "bottleneck alert 瓶颈提示",
        ["first_person"] = "f7 fpv camera 第一人称",
        ["first_person_fov"] = "fov field of view 视野",
        ["bvh_quality"] = "ray tracing bvh 加速结构",
        ["global_illumination_quality"] = "gi rtgi 全局光照",
        ["reflection_quality"] = "reflection 反射质量",
        ["vrs_enabled"] = "variable rate shading 可变速率着色",
        ["cutscene_bars"] = "letterbox black bars 过场黑边"
    };

    public static IReadOnlyList<SearchEntry> All => IndexLazy.Value;

    public static IReadOnlyList<SearchEntry> Search(string? query, int maxResults = 14)
    {
        var all = All;
        if (string.IsNullOrWhiteSpace(query))
        {
            return PopularIds
                .Select(id => all.FirstOrDefault(e => e.Id == id))
                .Where(e => e is not null)
                .Cast<SearchEntry>()
                .Take(maxResults)
                .ToList();
        }

        var tokens = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return all.Take(maxResults).ToList();
        }

        var scored = new List<(SearchEntry Entry, int Score)>();
        foreach (var entry in all)
        {
            var matchedAll = true;
            var score = 0;

            foreach (var rawToken in tokens)
            {
                var token = rawToken.ToLowerInvariant();
                var enLower = entry.TitleEn.ToLowerInvariant();
                var zhLower = entry.TitleZh.ToLowerInvariant();
                var keyLower = entry.TargetKey.ToLowerInvariant();
                var catEnLower = entry.CategoryEn.ToLowerInvariant();
                var catZhLower = entry.CategoryZh.ToLowerInvariant();

                if (enLower == token || zhLower == token || keyLower == token)
                {
                    score += 120;
                }
                else if (enLower.StartsWith(token, StringComparison.Ordinal) || zhLower.StartsWith(token, StringComparison.Ordinal))
                {
                    score += 80;
                }
                else if (enLower.Contains(token, StringComparison.Ordinal) || zhLower.Contains(token, StringComparison.Ordinal))
                {
                    score += 55;
                }
                else if (keyLower.Contains(token, StringComparison.Ordinal))
                {
                    score += 40;
                }
                else if (catEnLower.Contains(token, StringComparison.Ordinal) || catZhLower.Contains(token, StringComparison.Ordinal))
                {
                    score += 25;
                }
                else if (entry.SearchCorpus.Contains(token, StringComparison.Ordinal))
                {
                    score += 15;
                }
                else
                {
                    matchedAll = false;
                    break;
                }
            }

            if (matchedAll)
            {
                scored.Add((entry, score));
            }
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.TitleEn, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .Select(x => x.Entry)
            .ToList();
    }

    private static IReadOnlyList<SearchEntry> BuildIndex()
    {
        var list = new List<SearchEntry>();

        // 1. All INI-backed settings from SettingCatalog
        foreach (var def in SettingCatalog.All)
        {
            var titleEn = StringsEn.Map.GetValueOrDefault(def.LabelKey, def.Key);
            var titleZh = StringsZhCn.Map.GetValueOrDefault(def.LabelKey, titleEn);
            var descEn = StringsEn.Map.GetValueOrDefault(def.DescriptionKey, string.Empty);
            var descZh = StringsZhCn.Map.GetValueOrDefault(def.DescriptionKey, string.Empty);

            var (pageTag, catEn, catZh, glyph) = def.Category switch
            {
                "display" => ("display", "Display", "显示", "\uE7F4"),
                "controls" => ("controls", "Controls", "控制", "\uE7FC"),
                "upscaling" => ("graphics", "Graphics / Upscaling", "画质 / 超分与帧生成", "\uE9D9"),
                "rt" => ("graphics", "Graphics / Ray Tracing", "画质 / 光追与反射", "\uE706"),
                "textures" => ("graphics", "Graphics / Textures", "画质 / 纹理与密度", "\uE8B9"),
                "effects" => ("graphics", "Graphics / Post Effects", "画质 / 后期效果", "\uE790"),
                _ => ("graphics", "Graphics / Engine", "画质 / 引擎进阶", "\uE9E9")
            };

            var alias = ExtraAliases.GetValueOrDefault(def.Key, string.Empty);
            var env = def.EnvOverride ?? string.Empty;
            var corpus = $"{titleEn} {titleZh} {descEn} {descZh} {def.Key} {env} {alias} {string.Join(' ', def.Choices)}".ToLowerInvariant();

            list.Add(new SearchEntry($"set_{def.Key}", pageTag, def.Key, glyph, titleEn, titleZh, catEn, catZh, corpus));
        }

        // 2. Presets and Home actions
        Add(list, "preset_strip", "graphics", "preset_strip", "\uE734",
            "Quality presets", "画质预设", "Graphics", "画质",
            "series s series x advanced ps5 pro custom auto configure 预设 自动优化");
        Add(list, "home_play", "home", "home_launch", "\uE768",
            "Launch game & compile", "启动游戏与编译", "Home", "主页",
            "play start run launch compile pipeline 启动 开始 游玩 编译 管线");
        Add(list, "home_vram", "home", "home_vram", "\uE950",
            "VRAM estimate & trim", "显存估算与精简", "Home", "主页",
            "memory budget trim to fit 显存 内存 精简 预算");

        // 3. Display extras
        Add(list, "display_monitor", "display", "target_monitor", "\uE7F4",
            "Target monitor", "目标显示器", "Display", "显示",
            "monitor screen display last primary 多屏 显示器 屏幕");
        Add(list, "display_ultrawide", "display", "ultrawide", "\uE740",
            "Ultrawide options", "超宽屏选项", "Display", "显示",
            "21:9 32:9 ultrawide aspect ratio uw-options.ini 超宽屏 宽屏 带鱼屏");

        // 4. Controls extras
        Add(list, "controls_skip_intro", "controls", "skip_intro", "\uE768",
            "Skip intro videos", "跳过开场动画", "Controls", "控制",
            "skip intro startup skiPtOIIS 跳过 开场 动画");
        Add(list, "controls_rain_fix", "controls", "rain_fix", "\uE753",
            "Rain fix", "雨天修复", "Controls", "控制",
            "rain weather fix 雨天 天气 修复");
        Add(list, "controls_parachute", "controls", "parachute_guard", "\uE7BA",
            "Parachute crash guard", "跳伞崩溃保护", "Controls", "控制",
            "parachute mission crash 跳伞 崩溃 保护");
        Add(list, "controls_dualsense", "controls", "dualsense_section", "\uE7FC",
            "DualSense options", "DualSense 手柄选项", "Controls", "控制",
            "ps5 controller triggers haptics speaker volume bluetooth usb 手柄 扳机 震动 触觉 扬声器 音量");
        Add(list, "controls_bindings", "controls", "key_bindings", "\uE765",
            "Key bindings", "按键绑定", "Controls", "控制",
            "keyboard mouse remap bindings.ini 键位 按键 鼠标 绑定 改键");

        // 5. Mods
        Add(list, "mods_reshade", "mods", "reshade_toggle", "\uE74C",
            "ReShade integration", "ReShade 兼容加载", "Mods", "模组",
            "reshade dxgi.dll post processing shader 滤镜 画面增强");
        Add(list, "mods_native", "mods", "disable_native_mods", "\uE74C",
            "Mods & profiles", "模组与配置集", "Mods", "模组",
            "dll asi luau mod disable profile 模组 插件");

        // 5b. Gallery & Achievements
        Add(list, "gallery_photos", "gallery", "gallery_top", "\uEB9F",
            "Photo Mode gallery", "相册与拍照截图", "Gallery", "相册",
            "photo mode screenshot png gallery viewer album 相册 照片 截图 拍照 模式");
        Add(list, "achievements_list", "achievements", "achievements_top", "\uE734",
            "Achievements & save sync", "成就与存档同步", "Achievements", "成就",
            "achievement trophy gamerscore xbox sync save 成就 奖杯 同步 进度");

        // 6. Saves & Profiles
        Add(list, "saves_backup", "saves", "saves_active", "\uE74E",
            "Save backups & restore", "存档备份与恢复", "Saves", "存档与配置",
            "save backup restore shared saves 存档 备份 恢复");
        Add(list, "saves_profiles", "saves", "settings_profiles", "\uE78C",
            "Settings profiles (JSON)", "设置配置方案 (JSON)", "Saves", "存档与配置",
            "profile export import json 配置 导出 导入");

        // 7. System: Runtime Libraries, Updates, Compiler, Logs
        Add(list, "system_runtime_libs", "system", "runtime_libs", "\uE896",
            "Runtime libraries (download)", "运行库管理（在线下载）", "System", "系统",
            "dlss rr streamline fsr amd xess intel reshade dlss5 download sdk dll install 运行库 下载 安装 更新 动态库");
        Add(list, "system_updates", "system", "app_updates", "\uE895",
            "Check for updates (GitHub)", "检查更新 (GitHub)", "System", "系统",
            "update release version github check download new 更新 检查 版本 发布");
        Add(list, "system_checks", "system", "health_checks", "\uE9D5",
            "PC health checks", "电脑环境检查", "System", "系统",
            "hags developer mode vram ram pagefile disk 开发者模式 检查 诊断 硬件");
        Add(list, "system_compile", "system", "compile_section", "\uE9F5",
            "Shader & pipeline compiler", "着色器与管线编译", "System", "系统",
            "compile shader pipeline threads cache 编译 着色器 管线 线程 缓存");
        Add(list, "system_advanced", "system", "advanced_section", "\uE9E9",
            "Advanced runtime & env vars", "高级运行参数与环境变量", "System", "系统",
            "dstorage directstorage stream budget worker lazy pipelines dred env 环境变量 缓存上限");
        Add(list, "system_logs", "system", "logs_section", "\uE8A5",
            "Logs & crash reports", "日志与崩溃报告", "System", "系统",
            "log crash debug report 日志 崩溃 报告");

        // 8. Settings
        Add(list, "settings_language", "settings", "appearance", "\uE775",
            "Language & theme", "界面语言与主题", "Settings", "设置",
            "language chinese english dark light system theme 语言 中文 英文 主题 深色 浅色");
        Add(list, "settings_paths", "settings", "paths_section", "\uE8B7",
            "Folders & runtime paths", "目录与运行核心路径", "Settings", "设置",
            "folder path game exe data cache bindings mods auto detect 目录 路径 游戏");
        Add(list, "settings_about", "settings", "about_section", "\uE946",
            "About & updates", "关于与版本更新", "Settings", "设置",
            "about version github license update ditto 关于 版本 许可 更新");

        return list;
    }

    private static void Add(
        List<SearchEntry> list,
        string id,
        string pageTag,
        string targetKey,
        string glyph,
        string titleEn,
        string titleZh,
        string catEn,
        string catZh,
        string extra)
    {
        var corpus = $"{titleEn} {titleZh} {catEn} {catZh} {targetKey} {extra}".ToLowerInvariant();
        list.Add(new SearchEntry(id, pageTag, targetKey, glyph, titleEn, titleZh, catEn, catZh, corpus));
    }
}
