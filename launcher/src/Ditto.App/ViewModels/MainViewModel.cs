using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Ditto.Core.Localization;
using Ditto.Core.Models;
using Ditto.Core.Services;
using Microsoft.UI.Dispatching;

namespace Ditto.App.ViewModels;

public sealed class SettingItemViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _owner;
    private string _value;

    public SettingItemViewModel(MainViewModel owner, SettingDefinition def, string currentValue)
    {
        _owner = owner;
        Definition = def;
        _value = string.IsNullOrWhiteSpace(currentValue) ? "default" : currentValue;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SettingDefinition Definition { get; }
    public string Key => Definition.Key;
    public string Category => Definition.Category;
    public string[] Choices => Definition.Choices;
    public string Label => _owner.Loc.Get(Definition.LabelKey);
    public string Description => _owner.Loc.Get(Definition.DescriptionKey);

    public string Value
    {
        get => _value;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "default" : value;
            if (string.Equals(_value, next, StringComparison.OrdinalIgnoreCase)) return;
            _value = next;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            _owner.OnSettingItemChanged(Definition, next);
        }
    }

    public void SetSilently(string value)
    {
        var next = string.IsNullOrWhiteSpace(value) ? "default" : value;
        if (string.Equals(_value, next, StringComparison.OrdinalIgnoreCase)) return;
        _value = next;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
    }

    public void RefreshLocalization()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Description)));
    }
}

public sealed class KeyBindingRow : INotifyPropertyChanged
{
    private string _value;
    private readonly Action<string, string> _onChanged;

    public KeyBindingRow(string key, string value, Action<string, string> onChanged)
    {
        Key = key;
        _value = value;
        _onChanged = onChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; }

    public string Value
    {
        get => _value;
        set
        {
            if (_value == value) return;
            _value = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            _onChanged(Key, value);
        }
    }
}

public sealed class EnvVarRow
{
    public EnvVarRow(string key, string value)
    {
        Key = key;
        Value = value;
    }

    public string Key { get; set; }
    public string Value { get; set; }
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private DispatcherQueue? _dispatcher;
    private Process? _gameProcess;
    private Process? _compileProcess;
    private DateTimeOffset? _gameStartTime;
    private readonly Stack<PresetSnapshot> _undoStack = new();
    private SettingsIniDocument _settingsDoc = SettingsIniDocument.CreateDefault();
    private BindingsIniDocument _bindingsDoc = BindingsIniDocument.Parse(string.Empty);
    private bool _suppressSettingWrites;

    private string _activePresetId = PresetCatalog.CustomId;
    private string _statusMessage = string.Empty;
    private string _statusSeverity = "Informational";
    private bool _isStatusOpen;
    private bool _isBusySystem;
    private bool _isGameRunning;
    private bool _isCompiling;
    private int _isLaunchingGame;
    private int _isStartingCompile;
    private string _compileLogText = string.Empty;
    private string _selectedLogContent = string.Empty;
    private string _selectedLogPath = string.Empty;
    private string _modsError = string.Empty;
    private string _savesError = string.Empty;
    private SystemSnapshot? _systemSnapshot;
    private VramEstimateResult? _vramEstimate;
    private SettingDefinition? _inspectedSetting;
    private PlaytimeData _playtime = new();
    private ModProfileData _modProfiles = new();
    private CancellationTokenSource? _downloadCts;
    private string? _activeDownloadLibraryId;
    private double _downloadProgressPercent;
    private string _downloadProgressText = string.Empty;
    private UpdateCheckResult? _updateResult;
    private bool _isCheckingUpdates;
    private bool _isDownloadingUpdate;
    private double _updateDownloadPercent;
    private bool _isUpdatePopupVisible;
    private string _updateStageText = string.Empty;
    private CancellationTokenSource? _packBuildCts;
    private bool _isBuildingPack;
    private double _packBuildPercent;
    private string _packBuildStatusText = string.Empty;

    public MainViewModel()
    {
        Config = LauncherConfigStore.Load();
        Loc = new LocalizationService { CurrentLanguage = Config.Language };
        Loc.PropertyChanged += (_, _) => OnLanguageChanged();

        _playtime = LauncherConfigStore.LoadPlaytime();
        _modProfiles = LauncherConfigStore.LoadModProfiles();
        EnsureDefaultModProfile();

        ReloadSettingsAndBindings();
        RefreshSavedProfiles();
        RefreshMods();
        RefreshSaves();
        RefreshLogs();
        RefreshEnvVarRows();
        RefreshRuntimeLibraries();
        UpdateVramEstimate();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LauncherConfig Config { get; private set; }
    public LocalizationService Loc { get; }

    public ObservableCollection<SettingItemViewModel> AllSettings { get; } = [];
    public ObservableCollection<KeyBindingRow> CoreBindingRows { get; } = [];
    public ObservableCollection<KeyBindingRow> ActionBindingRows { get; } = [];
    public ObservableCollection<ModEntry> Mods { get; } = [];
    public ObservableCollection<string> ModProfileNames { get; } = [];
    public ObservableCollection<string> SavedProfileNames { get; } = [];
    public ObservableCollection<SaveFileEntry> SaveFiles { get; } = [];
    public ObservableCollection<SaveBackupEntry> SaveBackups { get; } = [];
    public ObservableCollection<DiscoveredSaveFolder> DiscoveredSaves { get; } = [];
    public ObservableCollection<string> LogFiles { get; } = [];
    public ObservableCollection<EnvVarRow> EnvVars { get; } = [];
    public ObservableCollection<RuntimeLibraryStatus> RuntimeLibraries { get; } = [];

    public string AppVersionText => $"v{UpdateCheckService.CurrentVersion}";
    public string? ActiveDownloadLibraryId { get => _activeDownloadLibraryId; private set { _activeDownloadLibraryId = value; Notify(); Notify(nameof(IsDownloadingRuntime)); } }
    public bool IsDownloadingRuntime => !string.IsNullOrEmpty(_activeDownloadLibraryId);
    public double DownloadProgressPercent { get => _downloadProgressPercent; private set { _downloadProgressPercent = value; Notify(); } }
    public string DownloadProgressText { get => _downloadProgressText; private set { _downloadProgressText = value; Notify(); } }

    public UpdateCheckResult? UpdateResult
    {
        get => _updateResult;
        private set
        {
            _updateResult = value;
            Notify();
            Notify(nameof(UpdateStatusSummary));
            Notify(nameof(LocalizedUpdateChangelog));
        }
    }
    public bool IsCheckingUpdates { get => _isCheckingUpdates; private set { _isCheckingUpdates = value; Notify(); Notify(nameof(UpdateStatusSummary)); } }
    public bool IsDownloadingUpdate { get => _isDownloadingUpdate; private set { _isDownloadingUpdate = value; Notify(); } }
    public double UpdateDownloadPercent { get => _updateDownloadPercent; private set { _updateDownloadPercent = value; Notify(); } }
    public bool IsUpdatePopupVisible { get => _isUpdatePopupVisible; private set { _isUpdatePopupVisible = value; Notify(); } }
    public string UpdateStageText { get => _updateStageText; private set { _updateStageText = value; Notify(); } }
    public string LocalizedUpdateChangelog
    {
        get
        {
            var text = UpdateCheckService.ExtractLocalizedChangelog(UpdateResult?.ReleaseNotes, Loc.IsChinese);
            return string.IsNullOrWhiteSpace(text) ? Loc.Get("UpdateNoChangelog") : text;
        }
    }

    public void DismissUpdatePopup() => IsUpdatePopupVisible = false;

    public void ShowPreviewUpdatePopup()
    {
        const string sampleNotes =
            "**Ditto v0.8.1** preview release notes.\n\n" +
            "### What's New\n" +
            "- **CPU & D3D12 Async Compute**: Wave 1 CPU command recording optimizations and 4-queue D3D12 Async Compute routing with low-fragmentation `CrossQueueBridge` sync.\n" +
            "- **Shader Compiler & `render.pack`**: Ported LMB DXIL optimization passes and Nerr raw reflection / water ray-cycle rules (rebuild `render.pack` via **System -> Build shader pack**).\n" +
            "- **Complete DLSS-RR Reflections**: Frame-1 unified `R16G16_FLOAT` hit-distance capture, `u4` Specular Motion Vectors, `RR_TOKSVIG` roughness broadening, and `ORDERED_WET` coat handling.\n\n" +
            "---\n\n" +
            "### 更新内容 (简体中文)\n" +
            "- **CPU 与 D3D12 异步计算**：Wave 1 CPU 命令录制优化，以及带低碎片 `CrossQueueBridge` 同步的 4 队列 D3D12 异步计算路由。\n" +
            "- **着色器编译与 `render.pack`**：移植 LMB DXIL 优化通道与 Nerr 原始反射 / 水面光线循环规则（请在 **系统 -> 生成着色器包** 重建 `render.pack`）。\n" +
            "- **完整 DLSS-RR 反射**：首帧生效的统一 `R16G16_FLOAT` 命中距离捕获、`u4` 镜面运动向量、`RR_TOKSVIG` 粗糙度展宽与 `ORDERED_WET` 湿润涂层处理。";

        UpdateResult = new UpdateCheckResult(
            UpdateCheckStatus.UpdateAvailable,
            UpdateCheckService.CurrentVersion,
            "v0.8.1",
            "Ditto v0.8.1",
            sampleNotes,
            "https://github.com/DobyKoishi/Ditto/releases/latest",
            "Ditto-v0.8.1-win-x64.zip",
            "https://github.com/DobyKoishi/Ditto/releases/latest/download/Ditto-v0.8.1-win-x64.zip",
            null,
            "https://github.com/DobyKoishi/Ditto/releases/latest/download/SHA256SUMS.txt");
        IsUpdatePopupVisible = true;
    }

    public string UpdateStatusSummary
    {
        get
        {
            if (IsCheckingUpdates) return Loc.Get("UpdateChecking");
            if (UpdateResult is null) return Loc.Get("UpdateNotChecked");
            return UpdateResult.Status switch
            {
                UpdateCheckStatus.UpToDate => $"{Loc.Get("UpdateUpToDate")} ({UpdateResult.LatestVersion})",
                UpdateCheckStatus.UpdateAvailable => $"{Loc.Get("UpdateAvailable")}: {UpdateResult.LatestVersion}",
                UpdateCheckStatus.NoReleasePublished => Loc.Get("UpdateNoRelease"),
                _ => $"{Loc.Get("UpdateFailed")}: {UpdateResult.ErrorMessage}"
            };
        }
    }

    public bool BindingsFileExists =>
        !string.IsNullOrWhiteSpace(Config.Paths.BindingsPath) && File.Exists(Config.Paths.BindingsPath);

    public RuntimeKind RuntimeKind => RuntimeLaunchBuilder.DetectRuntimeKind(Config.Paths.RuntimeExe);

    public string RuntimeBadgeText => RuntimeKind switch
    {
        RuntimeKind.Ditto => Loc.Get("RuntimeDitto"),
        _ => Loc.Get("RuntimeUnknown")
    };

    public bool CanAutoBuildCore =>
        !string.IsNullOrWhiteSpace(Config.Paths.GameDir) &&
        File.Exists(Path.Combine(Config.Paths.GameDir, RuntimeLaunchBuilder.GameExecutableName)) &&
        RuntimeLaunchBuilder.TryFindCoreBuilderExe(Config.Paths.RuntimeExe) is not null;

    public bool PathsConfigured =>
        !string.IsNullOrWhiteSpace(Config.Paths.GameDir) &&
        File.Exists(Path.Combine(Config.Paths.GameDir, RuntimeLaunchBuilder.GameExecutableName)) &&
        ((!string.IsNullOrWhiteSpace(Config.Paths.RuntimeExe) && File.Exists(Config.Paths.RuntimeExe)) ||
         RuntimeLaunchBuilder.TryFindCoreBuilderExe(Config.Paths.RuntimeExe) is not null);

    public string ConsoleProfile
    {
        get => Config.Launch.ConsoleProfile;
        set
        {
            var next = string.Equals(value, "series-s", StringComparison.OrdinalIgnoreCase) ? "series-s" : "series-x";
            if (Config.Launch.ConsoleProfile == next) return;
            Config.Launch.ConsoleProfile = next;
            LauncherConfigStore.Save(Config);
            _activePresetId = PresetCatalog.DetectMatchingPreset(_settingsDoc, next);
            UpdateVramEstimate();
            Notify();
            Notify(nameof(ActivePresetId));
            Notify(nameof(ActivePresetTitle));
            Notify(nameof(ActivePresetDescription));
        }
    }

    public string ActivePresetId => _activePresetId;

    public string ActivePresetTitle => _activePresetId switch
    {
        PresetCatalog.SeriesSId => Loc.Get("preset_series_s"),
        PresetCatalog.SeriesXId => Loc.Get("preset_series_x"),
        PresetCatalog.SeriesXAdvancedId => Loc.Get("preset_series_x_adv"),
        PresetCatalog.Ps5ProId => Loc.Get("preset_ps5_pro"),
        _ => Loc.Get("preset_custom")
    };

    public string ActivePresetDescription => _activePresetId switch
    {
        PresetCatalog.SeriesSId => Loc.Get("preset_series_s_desc"),
        PresetCatalog.SeriesXId => Loc.Get("preset_series_x_desc"),
        PresetCatalog.SeriesXAdvancedId => Loc.Get("preset_series_x_adv_desc"),
        PresetCatalog.Ps5ProId => Loc.Get("preset_ps5_pro_desc"),
        _ => Loc.Get("preset_custom_desc")
    };

    public bool CanUndoPreset => _undoStack.Count > 0;
    public bool IsGameRunning { get => _isGameRunning; private set { _isGameRunning = value; Notify(); Notify(nameof(GameStateLabel)); } }
    public bool IsCompiling { get => _isCompiling; private set { _isCompiling = value; Notify(); Notify(nameof(GameStateLabel)); } }
    public bool IsBusySystem { get => _isBusySystem; private set { _isBusySystem = value; Notify(); } }
    public bool IsBuildingPack { get => _isBuildingPack; private set { _isBuildingPack = value; Notify(); Notify(nameof(HasRenderPack)); Notify(nameof(CanBuildRenderPack)); } }
    public double PackBuildPercent { get => _packBuildPercent; private set { _packBuildPercent = value; Notify(); } }
    public string PackBuildStatusText { get => _packBuildStatusText; private set { _packBuildStatusText = value; Notify(); } }
    public bool HasRenderPack
    {
        get
        {
            var coreDir = RuntimeLibraryService.ResolveRuntimeBinDirectory(Config.Paths.RuntimeExe);
            return !string.IsNullOrWhiteSpace(coreDir) && File.Exists(Path.Combine(coreDir, "render.pack"));
        }
    }
    public bool CanBuildRenderPack => RuntimeLaunchBuilder.TryFindPackerExe(Config.Paths.RuntimeExe) is not null;

    public string GameStateLabel =>
        IsGameRunning ? Loc.Get("StatusRunning")
        : IsCompiling ? Loc.Get("StatusCompiling")
        : PathsConfigured ? Loc.Get("StatusReady")
        : Loc.Get("StatusError");

    public string StatusMessage { get => _statusMessage; private set { _statusMessage = value; Notify(); } }
    public string StatusSeverity { get => _statusSeverity; private set { _statusSeverity = value; Notify(); } }
    public bool IsStatusOpen { get => _isStatusOpen; set { _isStatusOpen = value; Notify(); } }

    public string TotalPlaytimeText => PlaytimeService.FormatDuration(_playtime.TotalSeconds, Loc.IsChinese);
    public string LastSessionText => PlaytimeService.FormatDuration(_playtime.LastSessionSeconds, Loc.IsChinese);

    public SystemSnapshot? SystemSnapshot { get => _systemSnapshot; private set { _systemSnapshot = value; Notify(); } }
    public VramEstimateResult? VramEstimate { get => _vramEstimate; private set { _vramEstimate = value; Notify(); Notify(nameof(VramRangeText)); Notify(nameof(VramStatusText)); Notify(nameof(RenderResText)); Notify(nameof(OutputResText)); } }

    public string VramRangeText => VramEstimate is null
        ? "-"
        : $"{VramEstimate.MinGb:0.0} - {VramEstimate.MaxGb:0.0} / {VramEstimate.BudgetGb:0.0} GB";

    public string VramStatusText => VramEstimate?.Status switch
    {
        "fit" => Loc.Get("HomeVramFit"),
        "tight" => Loc.Get("HomeVramTight"),
        "over" => Loc.Get("HomeVramOver"),
        _ => string.Empty
    };

    public string RenderResText => VramEstimate is null ? "-" : $"{VramEstimate.InternalWidth}x{VramEstimate.InternalHeight}";
    public string OutputResText => VramEstimate is null ? "-" : $"{VramEstimate.OutputWidth}x{VramEstimate.OutputHeight}";

    public SettingDefinition? InspectedSetting
    {
        get => _inspectedSetting;
        set
        {
            _inspectedSetting = value;
            Notify();
            Notify(nameof(InspectedLabel));
            Notify(nameof(InspectedDescription));
            Notify(nameof(InspectedTiming));
            Notify(nameof(InspectedFps));
            Notify(nameof(InspectedVram));
            Notify(nameof(InspectedLatency));
        }
    }

    public string InspectedLabel => InspectedSetting is null ? Loc.InspectorTitle : Loc.Get(InspectedSetting.LabelKey);
    public string InspectedDescription => InspectedSetting is null ? Loc.InspectorSelectHint : Loc.Get(InspectedSetting.DescriptionKey);
    public string InspectedTiming => InspectedSetting?.ApplyTiming switch
    {
        SettingApplyTiming.Live => Loc.Get("TimingLive"),
        SettingApplyTiming.Reset => Loc.Get("TimingReset"),
        SettingApplyTiming.Restart => Loc.Get("TimingRestart"),
        _ => "-"
    };
    public string InspectedFps => MapImpact(InspectedSetting?.FpsImpact);
    public string InspectedVram => MapImpact(InspectedSetting?.VramImpact);
    public string InspectedLatency => MapImpact(InspectedSetting?.LatencyImpact);

    public string ActiveSavesPath => SaveManagerService.GetSavesDirectory(Config.Paths.DataDir ?? string.Empty);
    public string? ActiveSavesLinkTarget => SaveManagerService.GetLinkTarget(ActiveSavesPath);
    public string ActiveModsPath => ModManagerService.GetDefaultModsDirectory(Config);
    public string ModsError { get => _modsError; private set { _modsError = value; Notify(); } }
    public string SavesError { get => _savesError; private set { _savesError = value; Notify(); } }
    public string CompileLogText { get => _compileLogText; private set { _compileLogText = value; Notify(); } }
    public string SelectedLogContent { get => _selectedLogContent; private set { _selectedLogContent = value; Notify(); } }
    public string SelectedLogPath { get => _selectedLogPath; private set { _selectedLogPath = value; Notify(); } }

    public string ActiveModProfile
    {
        get => _modProfiles.ActiveProfile;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || _modProfiles.ActiveProfile == value) return;
            _modProfiles.ActiveProfile = value;
            LauncherConfigStore.SaveModProfiles(_modProfiles);
            ModManagerService.ApplyModProfile(Config, _modProfiles, value);
            RefreshMods();
            Notify();
        }
    }

    public void AttachDispatcher(DispatcherQueue dispatcher) => _dispatcher = dispatcher;

    public void ShowStatus(string message, string severity = "Success")
    {
        RunOnUi(() =>
        {
            StatusMessage = message;
            StatusSeverity = severity;
            IsStatusOpen = true;
        });
    }

    public void ToggleLanguage()
    {
        Loc.ToggleLanguage();
        Config.Language = Loc.CurrentLanguage;
        LauncherConfigStore.Save(Config);
    }

    public void SetLanguage(string language)
    {
        Loc.CurrentLanguage = language;
        Config.Language = Loc.CurrentLanguage;
        LauncherConfigStore.Save(Config);
    }

    public void SetTheme(AppThemePreference theme)
    {
        if (Config.Theme == theme) return;
        Config.Theme = theme;
        LauncherConfigStore.Save(Config);
        Notify(nameof(Config));
        ThemeChanged?.Invoke(this, theme);
    }

    public event EventHandler<AppThemePreference>? ThemeChanged;

    public void SaveConfig()
    {
        LauncherConfigStore.Save(Config);
        Notify(nameof(RuntimeKind));
        Notify(nameof(RuntimeBadgeText));
        Notify(nameof(PathsConfigured));
        Notify(nameof(GameStateLabel));
        Notify(nameof(ActiveSavesPath));
        Notify(nameof(ActiveSavesLinkTarget));
        Notify(nameof(ActiveModsPath));
    }

    public void ReloadSettingsAndBindings()
    {
        _suppressSettingWrites = true;
        try
        {
            var settingsPath = string.IsNullOrWhiteSpace(Config.Paths.DataDir)
                ? string.Empty
                : SettingsIniStore.GetSettingsPath(Config.Paths.DataDir);
            _settingsDoc = !string.IsNullOrEmpty(settingsPath)
                ? SettingsIniStore.Load(settingsPath)
                : SettingsIniDocument.CreateDefault();

            AllSettings.Clear();
            foreach (var def in SettingCatalog.All)
            {
                var current = _settingsDoc.Get(def.Key) ?? "default";
                AllSettings.Add(new SettingItemViewModel(this, def, current));
            }

            _activePresetId = PresetCatalog.DetectMatchingPreset(_settingsDoc, Config.Launch.ConsoleProfile);

            CoreBindingRows.Clear();
            ActionBindingRows.Clear();
            if (BindingsFileExists)
            {
                _bindingsDoc = BindingsIniStore.Load(Config.Paths.BindingsPath);
                foreach (var key in BindingsIniStore.CoreOptionKeys)
                {
                    CoreBindingRows.Add(new KeyBindingRow(key, _bindingsDoc.Get(key) ?? string.Empty, OnBindingChanged));
                }
                foreach (var key in BindingsIniStore.ActionBindingKeys)
                {
                    ActionBindingRows.Add(new KeyBindingRow(key, _bindingsDoc.Get(key) ?? string.Empty, OnBindingChanged));
                }
            }
            else
            {
                _bindingsDoc = BindingsIniDocument.Parse("# Created by Ditto launcher.\n");
            }
            Notify(nameof(BindingsFileExists));
            Notify(nameof(ActivePresetId));
            Notify(nameof(ActivePresetTitle));
            Notify(nameof(ActivePresetDescription));
            UpdateVramEstimate();
        }
        finally
        {
            _suppressSettingWrites = false;
        }
    }

    public SettingItemViewModel? GetSetting(string key) =>
        AllSettings.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<SettingItemViewModel> GetSettingsByCategory(string category) =>
        AllSettings.Where(s => string.Equals(s.Category, category, StringComparison.OrdinalIgnoreCase));

    public void OnSettingItemChanged(SettingDefinition def, string value)
    {
        if (_suppressSettingWrites) return;
        try
        {
            _settingsDoc.Set(def.Key, value, def.Section);
            SaveCurrentSettingsIni();
            _activePresetId = PresetCatalog.DetectMatchingPreset(_settingsDoc, Config.Launch.ConsoleProfile);
            UpdateVramEstimate();
            Notify(nameof(ActivePresetId));
            Notify(nameof(ActivePresetTitle));
            Notify(nameof(ActivePresetDescription));
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public void ApplyPreset(string presetId)
    {
        if (presetId == PresetCatalog.CustomId)
        {
            if (Config.CustomPresetSnapshot is not null)
            {
                _undoStack.Push(CaptureCurrentFullSnapshot());
                ApplySnapshot(Config.CustomPresetSnapshot);
                _activePresetId = PresetCatalog.DetectMatchingPreset(_settingsDoc, Config.Launch.ConsoleProfile);
                NotifyPresetState();
                ShowStatus(Loc.Get("MsgUndoDone"), "Success");
            }
            return;
        }

        var preset = PresetCatalog.Find(presetId);
        if (preset is null) return;

        try
        {
            var currentFull = CaptureCurrentFullSnapshot();
            if (_activePresetId == PresetCatalog.CustomId)
            {
                Config.CustomPresetSnapshot = currentFull;
                LauncherConfigStore.Save(Config);
            }
            _undoStack.Push(PresetCatalog.CaptureSnapshot(_settingsDoc, Config.Launch.ConsoleProfile, preset));

            Config.Launch.ConsoleProfile = preset.ConsoleProfile;
            LauncherConfigStore.Save(Config);

            PresetCatalog.ApplyPreset(_settingsDoc, preset);
            SaveCurrentSettingsIni();
            SyncSettingViewModelsFromDoc();
            _activePresetId = preset.Id;
            UpdateVramEstimate();
            NotifyPresetState();
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public void UndoPreset()
    {
        if (_undoStack.Count == 0) return;
        try
        {
            var snap = _undoStack.Pop();
            ApplySnapshot(snap);
            _activePresetId = PresetCatalog.DetectMatchingPreset(_settingsDoc, Config.Launch.ConsoleProfile);
            NotifyPresetState();
            ShowStatus(Loc.Get("MsgUndoDone"), "Success");
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public void ApplyTrimToFit()
    {
        var budget = SystemSnapshot?.GpuVramGb ?? 12.0;
        var suggestions = VramEstimator.SuggestTrimToFit(_settingsDoc.GetAllValues(), Config.Launch.ConsoleProfile, budget);
        if (suggestions.Count == 0)
        {
            ShowStatus(Loc.Get("MsgNoTrimNeeded"), "Informational");
            return;
        }

        try
        {
            _undoStack.Push(CaptureCurrentFullSnapshot());
            foreach (var s in suggestions)
            {
                var def = SettingCatalog.Find(s.SettingKey);
                if (def is not null)
                {
                    _settingsDoc.Set(def.Key, s.SuggestedValue, def.Section);
                }
            }
            SaveCurrentSettingsIni();
            SyncSettingViewModelsFromDoc();
            _activePresetId = PresetCatalog.DetectMatchingPreset(_settingsDoc, Config.Launch.ConsoleProfile);
            UpdateVramEstimate();
            NotifyPresetState();
            ShowStatus($"{Loc.Get("MsgTrimApplied")} ({suggestions.Count})", "Success");
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public void ApplyAutoSettings()
    {
        try
        {
            var snapshot = SystemSnapshot ?? SystemHealthService.Collect(Config);
            var runtimeRoot = string.IsNullOrWhiteSpace(Config.Paths.RuntimeExe)
                ? null
                : RuntimeLaunchBuilder.GetRuntimeRoot(Config.Paths.RuntimeExe);
            var rec = AutoSettingsService.Recommend(snapshot, runtimeRoot);
            var preset = PresetCatalog.All.FirstOrDefault(p => string.Equals(p.Id, rec.PresetId, StringComparison.OrdinalIgnoreCase))
                ?? PresetCatalog.All[1];

            _undoStack.Push(CaptureCurrentFullSnapshot());
            PresetCatalog.ApplyPreset(_settingsDoc, preset);
            foreach (var (k, v) in rec.PictureOverrides)
            {
                var def = SettingCatalog.Find(k);
                _settingsDoc.Set(k, v, def?.Section ?? SettingSection.Picture);
            }
            foreach (var (k, v) in rec.UntestedOverrides)
            {
                var def = SettingCatalog.Find(k);
                _settingsDoc.Set(k, v, def?.Section ?? SettingSection.Untested);
            }

            Config.Launch.ConsoleProfile = rec.ConsoleProfile;
            Config.Launch.Ultrawide = rec.EnableUltrawide;
            LauncherConfigStore.Save(Config);
            SaveCurrentSettingsIni();
            SyncSettingViewModelsFromDoc();
            _activePresetId = PresetCatalog.DetectMatchingPreset(_settingsDoc, Config.Launch.ConsoleProfile);
            UpdateVramEstimate();
            NotifyPresetState();
            ShowStatus(
                $"{Loc.Get("MsgAutoConfigApplied")}: {Loc.Get(preset.NameKey)} | {rec.RecommendedResolution} | {rec.RecommendedUpscaler.ToUpperInvariant()} {rec.RecommendedUpscalerMode}",
                "Success");
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public async Task RefreshSystemAsync()
    {
        IsBusySystem = true;
        try
        {
            var snap = await Task.Run(() => SystemHealthService.Collect(Config));
            RunOnUi(() =>
            {
                SystemSnapshot = snap;
                UpdateVramEstimate();
            });
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
        finally
        {
            IsBusySystem = false;
        }
    }

    public void AutoDetectPaths()
    {
        LauncherConfigStore.AutoDiscoverPaths(Config);
        SaveConfig();
        ReloadSettingsAndBindings();
        RefreshMods();
        RefreshSaves();
        RefreshLogs();
        RefreshRuntimeLibraries();
        _ = RefreshSystemAsync();
        ShowStatus(Loc.Get("MsgPathsDetected"), "Success");
    }

    public string BuildCommandPreviewText()
    {
        if (!PathsConfigured) return Loc.HomeMissingPathsBanner;
        var psi = RuntimeLaunchBuilder.BuildPlayStartInfo(Config, _settingsDoc.GetAllValues());
        return RuntimeLaunchBuilder.FormatCommandPreview(psi);
    }

    public async Task<bool> EnsureCoreProgramBuiltAsync(CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(Config.Paths.RuntimeExe) && File.Exists(Config.Paths.RuntimeExe))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(Config.Paths.GameDir) ||
            !File.Exists(Path.Combine(Config.Paths.GameDir, RuntimeLaunchBuilder.GameExecutableName)))
        {
            ShowStatus(Loc.HomeMissingPathsBanner, "Warning");
            return false;
        }

        var builder = RuntimeLaunchBuilder.TryFindCoreBuilderExe(Config.Paths.RuntimeExe);
        if (builder is null)
        {
            ShowStatus(Loc.Get("RtConfigurePathFirst"), "Warning");
            return false;
        }

        if (string.IsNullOrWhiteSpace(Config.Paths.RuntimeExe))
        {
            var bundledCore = RuntimeLaunchBuilder.GetBundledCoreDirectory();
            Config.Paths.RuntimeExe = Path.Combine(bundledCore, "hustler.exe");
            SaveConfig();
        }

        ShowStatus(Loc.IsChinese ? "正在根据你的游戏文件生成 hustler.exe..." : "Building hustler.exe from your game files...", "Informational");
        var (ok, output) = await RuntimeLaunchBuilder.BuildCoreExecutableAsync(Config.Paths.GameDir, Config.Paths.RuntimeExe, ct);
        if (ok)
        {
            Notify(nameof(PathsConfigured));
            Notify(nameof(RuntimeKind));
            RefreshRuntimeLibraries();
            _ = RefreshSystemAsync();
            ShowStatus(Loc.IsChinese ? "hustler.exe 已生成" : "hustler.exe built successfully", "Success");
            return true;
        }

        ShowStatus((Loc.IsChinese ? "生成 hustler.exe 失败：" : "Failed to build hustler.exe: ") + output, "Error");
        return false;
    }

    public void CancelPackBuild()
    {
        try
        {
            _packBuildCts?.Cancel();
        }
        catch { }
    }

    public async Task<bool> EnsureRenderPackBuiltAsync(bool forceRebuild = false, CancellationToken ct = default)
    {
        var coreDir = RuntimeLibraryService.ResolveRuntimeBinDirectory(Config.Paths.RuntimeExe);
        if (string.IsNullOrWhiteSpace(coreDir))
        {
            coreDir = RuntimeLaunchBuilder.GetBundledCoreDirectory();
        }

        if (!string.IsNullOrWhiteSpace(coreDir))
        {
            Directory.CreateDirectory(coreDir);
            try { await RuntimeLaunchBuilder.EnsurePipelinesFileExtractedAsync(coreDir, ct); }
            catch (Exception ex) { ShowStatus(ex.Message, "Warning"); }
        }

        var packPath = Path.Combine(coreDir, "render.pack");
        if (!forceRebuild && File.Exists(packPath))
        {
            Notify(nameof(HasRenderPack));
            return true;
        }

        var packerExe = RuntimeLaunchBuilder.TryFindPackerExe(Config.Paths.RuntimeExe);
        if (packerExe is null)
        {
            if (File.Exists(packPath)) return true;
            ShowStatus(Loc.Get("SystemPackStatusMissing"), "Warning");
            return false;
        }

        if (string.IsNullOrWhiteSpace(Config.Paths.GameDir) ||
            !File.Exists(Path.Combine(Config.Paths.GameDir, RuntimeLaunchBuilder.GameExecutableName)))
        {
            ShowStatus(Loc.HomeMissingPathsBanner, "Warning");
            return false;
        }

        if (IsBuildingPack) return false;

        _packBuildCts?.Dispose();
        _packBuildCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var linkedCt = _packBuildCts.Token;

        IsBuildingPack = true;
        PackBuildPercent = 0;
        PackBuildStatusText = Loc.IsChinese ? "正在扫描游戏着色器..." : "Scanning game shaders...";

        try
        {
            var threads = Math.Max(1, Environment.ProcessorCount - 1);
            var gpuName = SystemSnapshot?.GpuName;
            var (ok, output) = await RuntimeLaunchBuilder.BuildRenderPackAsync(
                Config.Paths.GameDir,
                packPath,
                gpuName,
                threads,
                (done, total, line) =>
                {
                    RunOnUi(() =>
                    {
                        if (done >= 0 && total > 0)
                        {
                            PackBuildPercent = Math.Clamp(100.0 * done / total, 0, 100);
                            PackBuildStatusText = Loc.IsChinese
                                ? $"正在生成 render.pack：{done:N0} / {total:N0} ({PackBuildPercent:0}%)"
                                : $"Building render.pack: {done:N0} / {total:N0} ({PackBuildPercent:0}%)";
                        }
                        else if (!string.IsNullOrWhiteSpace(line))
                        {
                            PackBuildStatusText = line;
                        }
                    });
                },
                linkedCt);

            if (ok)
            {
                PackBuildPercent = 100;
                PackBuildStatusText = Loc.Get("OobePackReady");
                Notify(nameof(HasRenderPack));
                _ = RefreshSystemAsync();
                ShowStatus(Loc.Get("SystemPackDone"), "Success");
                return true;
            }

            var err = $"{Loc.Get("SystemPackFailed")}: {output}";
            PackBuildStatusText = err;
            ShowStatus(err, "Error");
            return false;
        }
        catch (OperationCanceledException)
        {
            PackBuildStatusText = Loc.Get("SystemPackCancelled");
            ShowStatus(Loc.Get("SystemPackCancelled"), "Informational");
            return false;
        }
        catch (Exception ex)
        {
            var err = $"{Loc.Get("SystemPackFailed")}: {ex.Message}";
            PackBuildStatusText = err;
            ShowStatus(err, "Error");
            return false;
        }
        finally
        {
            IsBuildingPack = false;
            _packBuildCts?.Dispose();
            _packBuildCts = null;
            Notify(nameof(HasRenderPack));
        }
    }

    public async Task<bool> EnsureCoreAssetsBuiltAsync(CancellationToken ct = default)
    {
        var coreDir = RuntimeLibraryService.ResolveRuntimeBinDirectory(Config.Paths.RuntimeExe);
        if (!string.IsNullOrWhiteSpace(coreDir) && Directory.Exists(coreDir))
        {
            try { await RuntimeLaunchBuilder.EnsurePipelinesFileExtractedAsync(coreDir, ct); }
            catch (Exception ex) { ShowStatus(ex.Message, "Warning"); }
        }

        if (!await EnsureCoreProgramBuiltAsync(ct)) return false;
        return await EnsureRenderPackBuiltAsync(forceRebuild: false, ct);
    }

    public async Task RebuildRenderPackAsync() =>
        await EnsureRenderPackBuiltAsync(forceRebuild: true);

    public async Task LaunchGameAsync()
    {
        if (IsGameRunning || !PathsConfigured)
        {
            if (!PathsConfigured) ShowStatus(Loc.HomeMissingPathsBanner, "Warning");
            return;
        }

        if (Interlocked.Exchange(ref _isLaunchingGame, 1) != 0) return;

        Process? proc = null;
        var monitorStarted = false;
        try
        {
            if (!await EnsureCoreAssetsBuiltAsync()) return;
            if (IsGameRunning) return;

            var logDir = RuntimeLaunchBuilder.GetLogDirectory(Config);
            Directory.CreateDirectory(logDir);
            Directory.CreateDirectory(Config.Paths.DataDir);
            Directory.CreateDirectory(Config.Paths.CacheDir);

            var logPath = Path.Combine(logDir, "play.log");
            var psi = RuntimeLaunchBuilder.BuildPlayStartInfo(Config, _settingsDoc.GetAllValues());
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start game process.");
            var startedProc = proc;
            var startTime = DateTimeOffset.UtcNow;
            _gameProcess = startedProc;
            _gameStartTime = startTime;
            IsGameRunning = true;

            if (Config.Launch.AutoMinimize && App.MainWindowInstance is not null)
            {
                App.MainWindowInstance.MinimizeWindow();
            }

            monitorStarted = true;
            _ = Task.Run(async () =>
            {
                int? exitCode = null;
                Exception? monitorError = null;
                try
                {
                    StreamWriter? logWriter = null;
                    try
                    {
                        logWriter = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
                    }
                    catch (IOException ex)
                    {
                        monitorError ??= ex;
                    }

                    await using (logWriter)
                    {
                        await Task.WhenAll(
                            ProcessLogPump.PumpStreamsAsync(
                                startedProc.StandardOutput,
                                startedProc.StandardError,
                                logWriter,
                                onWriteError: ex => monitorError ??= ex),
                            startedProc.WaitForExitAsync());
                    }

                    exitCode = startedProc.ExitCode;
                }
                catch (Exception ex)
                {
                    monitorError ??= ex;
                }
                finally
                {
                    var duration = (long)(DateTimeOffset.UtcNow - startTime).TotalSeconds;
                    try
                    {
                        _playtime = PlaytimeService.RecordSession(duration);
                    }
                    catch (Exception ex)
                    {
                        monitorError ??= ex;
                    }

                    Interlocked.CompareExchange(ref _gameProcess, null, startedProc);
                    _gameStartTime = null;

                    try
                    {
                        startedProc.Dispose();
                    }
                    catch
                    {
                        // Ignore disposal errors during process cleanup.
                    }

                    RunOnUi(() =>
                    {
                        IsGameRunning = false;
                        Notify(nameof(TotalPlaytimeText));
                        Notify(nameof(LastSessionText));
                        RefreshLogs();
                        if (monitorError is not null)
                        {
                            ShowStatus(monitorError.Message, "Error");
                        }
                        else if (exitCode.HasValue)
                        {
                            ShowStatus($"{Loc.Get("MsgGameExited")}: {exitCode.Value}", exitCode.Value == 0 ? "Informational" : "Warning");
                        }
                    });
                }
            });
        }
        catch (Exception ex)
        {
            if (proc is not null && !monitorStarted)
            {
                Interlocked.CompareExchange(ref _gameProcess, null, proc);
                try { proc.Dispose(); } catch { }
            }
            if (!monitorStarted)
            {
                _gameStartTime = null;
                IsGameRunning = false;
            }
            ShowStatus(ex.Message, "Error");
        }
        finally
        {
            Interlocked.Exchange(ref _isLaunchingGame, 0);
        }
    }

    public void StopGame()
    {
        try
        {
            var p = _gameProcess;
            if (p is { HasExited: false })
            {
                if (!p.CloseMainWindow())
                {
                    p.Kill(entireProcessTree: true);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Process exited and was disposed concurrently.
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public async Task StartCompileAsync()
    {
        if (IsCompiling || !PathsConfigured)
        {
            if (!PathsConfigured) ShowStatus(Loc.HomeMissingPathsBanner, "Warning");
            return;
        }

        if (Interlocked.Exchange(ref _isStartingCompile, 1) != 0) return;

        Process? proc = null;
        var monitorStarted = false;
        try
        {
            if (!await EnsureCoreAssetsBuiltAsync()) return;
            if (IsCompiling) return;

            var logDir = RuntimeLaunchBuilder.GetLogDirectory(Config);
            Directory.CreateDirectory(logDir);
            Directory.CreateDirectory(Config.Paths.DataDir);
            Directory.CreateDirectory(Config.Paths.CacheDir);

            var logPath = Path.Combine(logDir, "compile.log");
            var psi = RuntimeLaunchBuilder.BuildCompileStartInfo(Config);
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start compile process.");
            var startedProc = proc;
            _compileProcess = startedProc;
            CompileLogText = string.Empty;
            IsCompiling = true;

            monitorStarted = true;
            await Task.Run(async () =>
            {
                int? code = null;
                Exception? compileError = null;
                try
                {
                    StreamWriter? logWriter = null;
                    try
                    {
                        logWriter = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
                    }
                    catch (IOException ex)
                    {
                        compileError ??= ex;
                    }

                    var sb = new StringBuilder();
                    var lockObj = new object();
                    void Append(string line)
                    {
                        lock (lockObj)
                        {
                            sb.AppendLine(line);
                            if (sb.Length > 24000)
                            {
                                sb.Remove(0, sb.Length - 18000);
                            }
                            var snapshot = sb.ToString();
                            RunOnUi(() => CompileLogText = snapshot);
                        }
                    }

                    await using (logWriter)
                    {
                        await Task.WhenAll(
                            ProcessLogPump.PumpStreamsAsync(
                                startedProc.StandardOutput,
                                startedProc.StandardError,
                                logWriter,
                                Append,
                                onWriteError: ex => compileError ??= ex),
                            startedProc.WaitForExitAsync());
                    }

                    code = startedProc.ExitCode;
                }
                catch (Exception ex)
                {
                    compileError ??= ex;
                }
                finally
                {
                    Interlocked.CompareExchange(ref _compileProcess, null, startedProc);
                    try
                    {
                        startedProc.Dispose();
                    }
                    catch
                    {
                        // Ignore disposal errors during process cleanup.
                    }

                    RunOnUi(() =>
                    {
                        IsCompiling = false;
                        RefreshLogs();
                        _ = RefreshSystemAsync();
                        if (compileError is not null)
                        {
                            ShowStatus(compileError.Message, "Error");
                        }
                        else if (code.HasValue)
                        {
                            ShowStatus($"{Loc.Get("MsgCompileDone")}: {code.Value}", code.Value == 0 ? "Success" : "Warning");
                        }
                    });
                }
            });
        }
        catch (Exception ex)
        {
            if (proc is not null && !monitorStarted)
            {
                Interlocked.CompareExchange(ref _compileProcess, null, proc);
                try { proc.Dispose(); } catch { }
            }
            if (!monitorStarted)
            {
                IsCompiling = false;
            }
            ShowStatus(ex.Message, "Error");
        }
        finally
        {
            Interlocked.Exchange(ref _isStartingCompile, 0);
        }
    }

    public void CancelCompile()
    {
        try
        {
            var p = _compileProcess;
            if (p is { HasExited: false })
            {
                p.Kill(entireProcessTree: true);
            }
        }
        catch (ObjectDisposedException)
        {
            // Process exited and was disposed concurrently.
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public void ResetPlaytime()
    {
        _playtime = PlaytimeService.Reset();
        Notify(nameof(TotalPlaytimeText));
        Notify(nameof(LastSessionText));
    }

    public void RefreshMods()
    {
        ModsError = string.Empty;
        Mods.Clear();
        ModProfileNames.Clear();
        foreach (var key in _modProfiles.EnabledFilesByProfile.Keys.OrderBy(k => k))
        {
            ModProfileNames.Add(key);
        }

        try
        {
            foreach (var mod in ModManagerService.ListMods(Config))
            {
                Mods.Add(mod);
            }
        }
        catch (Exception ex)
        {
            ModsError = ex.Message;
        }
        Notify(nameof(ActiveModsPath));
    }

    public void ToggleMod(ModEntry mod, bool enabled)
    {
        try
        {
            ModManagerService.SetModEnabled(mod, enabled);
            ModManagerService.CaptureActiveModProfile(Config, _modProfiles);
            RefreshMods();
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public void CreateModProfile(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var clean = name.Trim();
        _modProfiles.EnabledFilesByProfile[clean] = [];
        _modProfiles.ActiveProfile = clean;
        LauncherConfigStore.SaveModProfiles(_modProfiles);
        RefreshMods();
        Notify(nameof(ActiveModProfile));
    }

    public void DeleteModProfile(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == "Default") return;
        _modProfiles.EnabledFilesByProfile.Remove(name);
        _modProfiles.ActiveProfile = "Default";
        LauncherConfigStore.SaveModProfiles(_modProfiles);
        RefreshMods();
        Notify(nameof(ActiveModProfile));
    }

    public void RefreshSaves()
    {
        SavesError = string.Empty;
        SaveFiles.Clear();
        SaveBackups.Clear();
        DiscoveredSaves.Clear();
        try
        {
            if (!string.IsNullOrWhiteSpace(Config.Paths.DataDir))
            {
                foreach (var f in SaveManagerService.ListSaves(Config.Paths.DataDir)) SaveFiles.Add(f);
                foreach (var b in SaveManagerService.ListBackups(Config.Paths.DataDir)) SaveBackups.Add(b);
            }
            foreach (var d in SaveManagerService.DiscoverSiblingSaveFolders(Config)) DiscoveredSaves.Add(d);
        }
        catch (Exception ex)
        {
            SavesError = ex.Message;
        }
        Notify(nameof(ActiveSavesPath));
        Notify(nameof(ActiveSavesLinkTarget));
    }

    public void BackupSaves()
    {
        try
        {
            var entry = SaveManagerService.CreateBackup(Config.Paths.DataDir);
            RefreshSaves();
            ShowStatus($"{Loc.Get("MsgBackupCreated")}: {entry.Name}", "Success");
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public void RestoreSaveBackup(SaveBackupEntry backup)
    {
        try
        {
            SaveManagerService.RestoreBackup(Config.Paths.DataDir, backup.FullPath);
            RefreshSaves();
            ShowStatus($"{Loc.Get("MsgBackupRestored")}: {backup.Name}", "Success");
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    public void SwitchToSaveDataRoot(DiscoveredSaveFolder discovered)
    {
        var titleDir = Directory.GetParent(discovered.SavesPath);
        var dataDir = titleDir?.Parent;
        if (dataDir is null) return;
        Config.Paths.DataDir = dataDir.FullName;
        SaveConfig();
        ReloadSettingsAndBindings();
        RefreshSaves();
        ShowStatus($"{Loc.Get("UseFolderButton")}: {dataDir.FullName}", "Success");
    }

    public void RefreshSavedProfiles()
    {
        SavedProfileNames.Clear();
        foreach (var name in Config.Profiles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            SavedProfileNames.Add(name);
        }
    }

    public void SaveCurrentAsProfile(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var clean = name.Trim();
        Config.Profiles[clean] = new SavedSettingsProfile
        {
            Name = clean,
            ConsoleProfile = Config.Launch.ConsoleProfile,
            Settings = _settingsDoc.GetAllValues(),
            SavedAt = DateTimeOffset.UtcNow
        };
        Config.ActiveProfile = clean;
        LauncherConfigStore.Save(Config);
        RefreshSavedProfiles();
        ShowStatus($"{Loc.Get("MsgProfileSaved")}: {clean}", "Success");
    }

    public void LoadSavedProfile(string name)
    {
        if (!Config.Profiles.TryGetValue(name, out var profile)) return;
        _undoStack.Push(CaptureCurrentFullSnapshot());
        Config.Launch.ConsoleProfile = profile.ConsoleProfile;
        Config.ActiveProfile = name;
        LauncherConfigStore.Save(Config);

        foreach (var (key, value) in profile.Settings)
        {
            var def = SettingCatalog.Find(key);
            _settingsDoc.Set(key, value, def?.Section ?? SettingSection.Untested);
        }
        SaveCurrentSettingsIni();
        SyncSettingViewModelsFromDoc();
        _activePresetId = PresetCatalog.DetectMatchingPreset(_settingsDoc, Config.Launch.ConsoleProfile);
        UpdateVramEstimate();
        NotifyPresetState();
        ShowStatus($"{Loc.Get("MsgProfileLoaded")}: {name}", "Success");
    }

    public void DeleteSavedProfile(string name)
    {
        if (!Config.Profiles.Remove(name)) return;
        LauncherConfigStore.Save(Config);
        RefreshSavedProfiles();
    }

    public void ExportActiveProfile(string filePath)
    {
        var profile = new SavedSettingsProfile
        {
            Name = Config.ActiveProfile,
            ConsoleProfile = Config.Launch.ConsoleProfile,
            Settings = _settingsDoc.GetAllValues(),
            SavedAt = DateTimeOffset.UtcNow
        };
        LauncherConfigStore.ExportProfileJson(filePath, profile);
        ShowStatus($"{Loc.Get("MsgProfileExported")}: {Path.GetFileName(filePath)}", "Success");
    }

    public void ImportProfileFromJson(string filePath)
    {
        var profile = LauncherConfigStore.ImportProfileJson(filePath);
        Config.Profiles[profile.Name] = profile;
        LauncherConfigStore.Save(Config);
        RefreshSavedProfiles();
        ShowStatus($"{Loc.Get("MsgProfileImported")}: {profile.Name}", "Success");
    }

    public void RefreshLogs()
    {
        LogFiles.Clear();
        var logDir = RuntimeLaunchBuilder.GetLogDirectory(Config);
        if (Directory.Exists(logDir))
        {
            foreach (var f in new DirectoryInfo(logDir).EnumerateFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                LogFiles.Add(f.FullName);
            }
        }
        var crashLog = string.IsNullOrWhiteSpace(Config.Paths.DataDir)
            ? string.Empty
            : Path.Combine(Config.Paths.DataDir, SettingsIniStore.TitleId, "crashes.log");
        if (!string.IsNullOrEmpty(crashLog) && File.Exists(crashLog))
        {
            LogFiles.Add(crashLog);
        }
    }

    public void OpenLogFile(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            if (text.Length > 40000)
            {
                text = "... (tail)\n" + text[^40000..];
            }
            SelectedLogPath = path;
            SelectedLogContent = text;
        }
        catch (Exception ex)
        {
            SelectedLogContent = ex.Message;
        }
    }

    public void RefreshEnvVarRows()
    {
        EnvVars.Clear();
        foreach (var (k, v) in Config.CustomEnvVars.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            EnvVars.Add(new EnvVarRow(k, v));
        }
    }

    public void AddEnvVar(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        Config.CustomEnvVars[key.Trim()] = value ?? string.Empty;
        LauncherConfigStore.Save(Config);
        RefreshEnvVarRows();
    }

    public void RefreshRuntimeLibraries()
    {
        RunOnUi(() =>
        {
            RuntimeLibraries.Clear();
            foreach (var status in RuntimeLibraryService.InspectAll(Config.Paths.RuntimeExe))
            {
                RuntimeLibraries.Add(status);
            }
            Notify(nameof(RuntimeLibraries));
        });
    }

    public async Task DownloadRuntimeLibraryAsync(string libraryId)
    {
        if (IsDownloadingRuntime) return;
        var targetRuntimeExe = !string.IsNullOrWhiteSpace(Config.Paths.RuntimeExe)
            ? Config.Paths.RuntimeExe
            : Path.Combine(RuntimeLaunchBuilder.GetBundledCoreDirectory(), "hustler.exe");

        _downloadCts = new CancellationTokenSource();
        ActiveDownloadLibraryId = libraryId;
        DownloadProgressPercent = 0;
        DownloadProgressText = Loc.Get("RtResolving");

        var progress = new Progress<RuntimeDownloadProgress>(p =>
        {
            RunOnUi(() =>
            {
                DownloadProgressPercent = p.Percent;
                var stage = Loc.Get(p.StageKey);
                if (p.TotalBytes is > 0 && p.BytesReceived > 0)
                {
                    var mbGot = p.BytesReceived / (1024.0 * 1024.0);
                    var mbTot = p.TotalBytes.Value / (1024.0 * 1024.0);
                    DownloadProgressText = $"{stage} {mbGot:0.0} / {mbTot:0.0} MB";
                }
                else
                {
                    DownloadProgressText = stage;
                }
            });
        });

        try
        {
            await RuntimeLibraryService.DownloadAndInstallAsync(libraryId, targetRuntimeExe, progress, _downloadCts.Token);
            RefreshRuntimeLibraries();
            await RefreshSystemAsync();
            var spec = RuntimeLibraryService.Catalog.FirstOrDefault(s => s.Id == libraryId);
            var label = spec is null ? libraryId : (Loc.IsChinese ? spec.NameZh : spec.NameEn);
            ShowStatus($"{Loc.Get("RtInstalledMsg")}: {label}", "Success");
        }
        catch (OperationCanceledException)
        {
            ShowStatus(Loc.Get("RtDownloadCancelled"), "Informational");
        }
        catch (Exception ex)
        {
            ShowStatus($"{Loc.Get("RtDownloadFailed")}: {ex.Message}", "Error");
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            ActiveDownloadLibraryId = null;
            DownloadProgressPercent = 0;
            DownloadProgressText = string.Empty;
        }
    }

    public void CancelRuntimeDownload()
    {
        try { _downloadCts?.Cancel(); } catch { }
    }

    public async Task CheckForUpdatesAsync(bool showToast = true, bool showPopupIfAvailable = false)
    {
        if (IsCheckingUpdates) return;
        IsCheckingUpdates = true;
        try
        {
            var res = await UpdateCheckService.CheckForUpdatesAsync();
            RunOnUi(() =>
            {
                UpdateResult = res;
                if (res.Status == UpdateCheckStatus.UpdateAvailable && showPopupIfAvailable)
                {
                    IsUpdatePopupVisible = true;
                    return;
                }
                if (showToast)
                {
                    var sev = res.Status switch
                    {
                        UpdateCheckStatus.UpdateAvailable => "Success",
                        UpdateCheckStatus.Error => "Error",
                        _ => "Informational"
                    };
                    ShowStatus(UpdateStatusSummary, sev);
                }
            });
        }
        finally
        {
            RunOnUi(() => IsCheckingUpdates = false);
        }
    }

    public async Task InstallUpdateAsync()
    {
        if (IsDownloadingUpdate || UpdateResult?.AssetDownloadUrl is not { Length: > 0 }) return;
        if (IsGameRunning)
        {
            ShowStatus(Loc.Get("UpdateCloseGameFirst"), "Warning");
            return;
        }

        IsDownloadingUpdate = true;
        UpdateDownloadPercent = 0;
        UpdateStageText = Loc.Get("UpdateStageDownloading");
        try
        {
            var prog = new Progress<UpdateInstallProgress>(p => RunOnUi(() =>
            {
                UpdateDownloadPercent = p.Percent;
                UpdateStageText = p.Stage switch
                {
                    "verifying" => Loc.Get("UpdateStageVerifying"),
                    "extracting" => Loc.Get("UpdateStageExtracting"),
                    "applying" => Loc.Get("UpdateStageApplying"),
                    _ => Loc.Get("UpdateStageDownloading")
                };
            }));

            var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var extBin = RuntimeLibraryService.ResolveRuntimeBinDirectory(Config.Paths.RuntimeExe);
            var staged = await UpdateCheckService.DownloadAndStageUpdateAsync(UpdateResult, installDir, extBin, prog);

            if (staged.CanApplyInPlace && !string.IsNullOrWhiteSpace(staged.ScriptPath))
            {
                UpdateStageText = Loc.Get("UpdateStageApplying");
                UpdateCheckService.LaunchApplyScript(staged.ScriptPath);
                ShowStatus(Loc.Get("UpdateStageApplying"), "Success");
                await Task.Delay(350);
                RunOnUi(() => Microsoft.UI.Xaml.Application.Current.Exit());
            }
            else
            {
                IsUpdatePopupVisible = false;
                ShowStatus(Loc.Get("UpdateFolderReadOnlyFallback"), "Warning");
                OpenDirectoryInExplorer(Path.GetDirectoryName(staged.ZipPath) ?? string.Empty);
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"{Loc.Get("UpdateFailed")}: {ex.Message}", "Error");
        }
        finally
        {
            RunOnUi(() =>
            {
                IsDownloadingUpdate = false;
                UpdateDownloadPercent = 0;
                UpdateStageText = string.Empty;
            });
        }
    }

    public Task DownloadUpdateAssetAsync() => InstallUpdateAsync();

    public void RemoveEnvVar(string key)
    {
        if (Config.CustomEnvVars.Remove(key))
        {
            LauncherConfigStore.Save(Config);
            RefreshEnvVarRows();
        }
    }

    public static void OpenDirectoryInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void OpenUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch { }
    }

    private void SaveCurrentSettingsIni()
    {
        if (string.IsNullOrWhiteSpace(Config.Paths.DataDir)) return;
        var path = SettingsIniStore.GetSettingsPath(Config.Paths.DataDir);
        SettingsIniStore.Save(path, _settingsDoc);
    }

    private void OnBindingChanged(string key, string value)
    {
        if (_suppressSettingWrites || string.IsNullOrWhiteSpace(Config.Paths.BindingsPath)) return;
        try
        {
            _bindingsDoc.Set(key, value);
            BindingsIniStore.Save(Config.Paths.BindingsPath, _bindingsDoc);
            ShowStatus($"{Loc.Get("MsgBindingsSaved")}: {key}", "Success");
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, "Error");
        }
    }

    private PresetSnapshot CaptureCurrentFullSnapshot()
    {
        var snap = new PresetSnapshot { ConsoleProfile = Config.Launch.ConsoleProfile };
        foreach (var def in SettingCatalog.All)
        {
            var val = _settingsDoc.Get(def.Key);
            if (def.Section == SettingSection.Picture) snap.PictureValues[def.Key] = val;
            else snap.UntestedValues[def.Key] = val;
        }
        return snap;
    }

    private void ApplySnapshot(PresetSnapshot snap)
    {
        Config.Launch.ConsoleProfile = snap.ConsoleProfile;
        LauncherConfigStore.Save(Config);
        PresetCatalog.RestoreSnapshot(_settingsDoc, snap);
        SaveCurrentSettingsIni();
        SyncSettingViewModelsFromDoc();
        UpdateVramEstimate();
    }

    private void SyncSettingViewModelsFromDoc()
    {
        _suppressSettingWrites = true;
        try
        {
            foreach (var item in AllSettings)
            {
                item.SetSilently(_settingsDoc.Get(item.Key) ?? "default");
            }
        }
        finally
        {
            _suppressSettingWrites = false;
        }
    }

    private void UpdateVramEstimate()
    {
        var budget = SystemSnapshot?.GpuVramGb ?? 12.0;
        VramEstimate = VramEstimator.Estimate(_settingsDoc.GetAllValues(), Config.Launch.ConsoleProfile, budget);
    }

    private void NotifyPresetState()
    {
        Notify(nameof(ConsoleProfile));
        Notify(nameof(ActivePresetId));
        Notify(nameof(ActivePresetTitle));
        Notify(nameof(ActivePresetDescription));
        Notify(nameof(CanUndoPreset));
    }

    private void OnLanguageChanged()
    {
        foreach (var item in AllSettings) item.RefreshLocalization();
        Notify(nameof(RuntimeBadgeText));
        Notify(nameof(GameStateLabel));
        Notify(nameof(ActivePresetTitle));
        Notify(nameof(ActivePresetDescription));
        Notify(nameof(VramStatusText));
        Notify(nameof(TotalPlaytimeText));
        Notify(nameof(LastSessionText));
        Notify(nameof(InspectedLabel));
        Notify(nameof(InspectedDescription));
        Notify(nameof(InspectedTiming));
        Notify(nameof(InspectedFps));
        Notify(nameof(InspectedVram));
        Notify(nameof(InspectedLatency));
        Notify(nameof(UpdateStatusSummary));
        Notify(nameof(LocalizedUpdateChangelog));
        _ = RefreshSystemAsync();
    }

    private void EnsureDefaultModProfile()
    {
        if (!_modProfiles.EnabledFilesByProfile.ContainsKey("Default"))
        {
            _modProfiles.EnabledFilesByProfile["Default"] = [];
        }
    }

    private string MapImpact(string? impact) => impact switch
    {
        "low" => Loc.Get("ImpactLow"),
        "medium" => Loc.Get("ImpactMedium"),
        "high" => Loc.Get("ImpactHigh"),
        "none" => Loc.Get("ImpactNone"),
        _ => "-"
    };

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    private void Notify([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
