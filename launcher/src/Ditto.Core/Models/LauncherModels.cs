namespace Ditto.Core.Models;

public enum RuntimeKind
{
    Ditto,
    Unknown
}

public enum AppThemePreference
{
    System,
    Light,
    Dark
}

public enum SettingSection
{
    Picture,
    Untested,
    Layer
}

public enum SettingApplyTiming
{
    Live,
    Reset,
    Restart
}

public sealed record SettingDefinition(
    string Key,
    SettingSection Section,
    string Category,
    string LabelKey,
    string DescriptionKey,
    string[] Choices,
    string DefaultValue,
    SettingApplyTiming ApplyTiming,
    string FpsImpact,
    string VramImpact,
    string LatencyImpact,
    string? EnvOverride = null);

public sealed record GraphicsPreset(
    string Id,
    string NameKey,
    string SummaryKey,
    string ConsoleProfile,
    IReadOnlyDictionary<string, string> PictureValues,
    IReadOnlyDictionary<string, string> UntestedValues);

public sealed class PresetSnapshot
{
    public string ConsoleProfile { get; set; } = "series-x";
    public Dictionary<string, string?> PictureValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string?> UntestedValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LauncherConfig
{
    public LauncherPaths Paths { get; set; } = new();
    public LaunchOptions Launch { get; set; } = new();
    public string Language { get; set; } = "zh-CN";
    public AppThemePreference Theme { get; set; } = AppThemePreference.System;
    public bool RememberWindowState { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public bool OobeCompleted { get; set; }
    public string ActiveProfile { get; set; } = "Default";
    public Dictionary<string, SavedSettingsProfile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> CustomEnvVars { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public PresetSnapshot? CustomPresetSnapshot { get; set; }
}

public sealed class LauncherPaths
{
    public string GameDir { get; set; } = string.Empty;
    public string RuntimeExe { get; set; } = string.Empty;
    public string DataDir { get; set; } = string.Empty;
    public string CacheDir { get; set; } = string.Empty;
    public string BindingsPath { get; set; } = string.Empty;
    public string ExtraModsDir { get; set; } = string.Empty;
}

public sealed class LaunchOptions
{
    public string ConsoleProfile { get; set; } = "series-x";
    public bool SkipIntro { get; set; } = true;
    public bool DisableNativeMods { get; set; } = false;
    public bool EnableReShade { get; set; } = true;
    public int DStorageCacheGb { get; set; } = 15;
    public int? StreamBudgetMb { get; set; }
    public int? CardBudgetMb { get; set; }
    public int? SubrenderWorkers { get; set; }
    public bool LazyPipelines { get; set; }
    public string PrepareMode { get; set; } = "full";
    public int CompileThreads { get; set; } = Environment.ProcessorCount;
    public bool RainFix { get; set; } = true;
    public bool WeatherFix { get; set; } = true;
    public bool ParachuteGuard { get; set; }
    public bool AsyncCompute { get; set; } = true;
    public bool AllowTearing { get; set; } = true;
    public bool Vsync { get; set; }
    public bool Ultrawide { get; set; }
    public bool NoLetterbox { get; set; } = true;
    public bool UltimateEdition { get; set; } = true;
    public bool ViceCityPack { get; set; } = true;
    public bool GpuCrashDiagnostics { get; set; }
    public bool GpuCrashAuto { get; set; } = true;
    public bool AutoMinimize { get; set; }
    public string GameDisplay { get; set; } = "last";
    public string DualSenseInput { get; set; } = "auto";
    public bool DualSenseTriggers { get; set; } = true;
    public string DualSenseTriggerStrength { get; set; } = "strong";
    public string DualSenseLightbar { get; set; } = "dynamic";
    public bool DualSenseHaptics { get; set; } = true;
    public string DualSenseSpeaker { get; set; } = "both";
    public int DualSenseSpeakerVolume { get; set; } = 100;
}

public sealed class SavedSettingsProfile
{
    public string Name { get; set; } = "Default";
    public string ConsoleProfile { get; set; } = "series-x";
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PlaytimeData
{
    public int Version { get; set; } = 1;
    public long TotalSeconds { get; set; }
    public long LastSessionSeconds { get; set; }
}

public sealed class WindowStateData
{
    public int X { get; set; } = 120;
    public int Y { get; set; } = 80;
    public int Width { get; set; } = 1260;
    public int Height { get; set; } = 820;
    public bool Maximized { get; set; }
}

public sealed record DisplayMonitorInfo(
    string DeviceName,
    string FriendlyName,
    int Width,
    int Height,
    int RefreshRate,
    bool IsPrimary);

public sealed record HealthCheckItem(
    string Id,
    string TitleKey,
    string Status,
    string Detail,
    string? ActionType = null,
    string? ActionTarget = null);

public sealed record SystemSnapshot(
    string CpuName,
    int LogicalCores,
    string GpuName,
    double GpuVramGb,
    string DriverVersion,
    double TotalRamGb,
    double AvailableRamGb,
    int MemoryModuleCount,
    bool? IsSingleChannel,
    double PageFileTotalMb,
    bool? HagsEnabled,
    bool? DeveloperModeEnabled,
    double? GameDriveFreeGb,
    double? CacheDriveFreeGb,
    long PipelineCacheFiles,
    double PipelineCacheMb,
    long ShaderCacheFiles,
    double ShaderCacheMb,
    double DStorageCacheGb,
    IReadOnlyList<DisplayMonitorInfo> Monitors,
    IReadOnlyList<HealthCheckItem> Checks);

public sealed record ModEntry(
    string FileName,
    string FullPath,
    string SourceFolder,
    string Kind,
    bool Enabled,
    long SizeBytes);

public sealed class ModProfileData
{
    public string ActiveProfile { get; set; } = "Default";
    public Dictionary<string, List<string>> EnabledFilesByProfile { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record SaveFileEntry(
    string FileName,
    string FullPath,
    long SizeBytes,
    DateTimeOffset LastWriteTime);

public sealed record SaveBackupEntry(
    string Name,
    string FullPath,
    int FileCount,
    long TotalBytes,
    DateTimeOffset CreatedAt);

public sealed record DiscoveredSaveFolder(
    string Label,
    string SavesPath,
    int FileCount,
    DateTimeOffset? LatestWrite);

public sealed record VramEstimateResult(
    int OutputWidth,
    int OutputHeight,
    int InternalWidth,
    int InternalHeight,
    double MinGb,
    double MaxGb,
    double BudgetGb,
    string Status,
    IReadOnlyList<VramBreakdownItem> Breakdown);

public sealed record VramBreakdownItem(
    string LabelKey,
    double Gigabytes,
    string? TargetSettingKey);

public sealed record TrimSuggestion(
    string SettingKey,
    string CurrentValue,
    string SuggestedValue,
    double SavedGbEstimate);
