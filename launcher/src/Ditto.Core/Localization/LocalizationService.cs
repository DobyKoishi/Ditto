using System.ComponentModel;

namespace Ditto.Core.Localization;

public sealed class LocalizationService : INotifyPropertyChanged
{
    private string _language = "zh-CN";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string CurrentLanguage
    {
        get => _language;
        set
        {
            var normalized = string.Equals(value, "en-US", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-CN";
            if (_language == normalized) return;
            _language = normalized;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    public bool IsChinese => _language == "zh-CN";

    public void ToggleLanguage() => CurrentLanguage = IsChinese ? "en-US" : "zh-CN";

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        var table = IsChinese ? StringsZhCn.Map : StringsEn.Map;
        if (table.TryGetValue(key, out var val)) return val;
        if (StringsEn.Map.TryGetValue(key, out var fallback)) return fallback;
        return key;
    }

    // Strongly-typed accessors so WinUI XAML bindings refresh cleanly on language change.
    public string AppTitle => Get(nameof(AppTitle));
    public string NavHome => Get(nameof(NavHome));
    public string NavGraphics => Get(nameof(NavGraphics));
    public string NavDisplay => Get(nameof(NavDisplay));
    public string NavControls => Get(nameof(NavControls));
    public string NavMods => Get(nameof(NavMods));
    public string NavGallery => Get(nameof(NavGallery));
    public string NavAchievements => Get(nameof(NavAchievements));
    public string NavSaves => Get(nameof(NavSaves));
    public string NavSystem => Get(nameof(NavSystem));
    public string NavSettings => Get(nameof(NavSettings));
    public string ToggleLanguageLabel => Get("ToggleLanguage");
    public string ThemeLight => Get(nameof(ThemeLight));
    public string ThemeDark => Get(nameof(ThemeDark));
    public string ThemeSystem => Get(nameof(ThemeSystem));
    public string PlayButton => Get(nameof(PlayButton));
    public string StopButton => Get(nameof(StopButton));
    public string UndoButton => Get(nameof(UndoButton));
    public string RefreshButton => Get(nameof(RefreshButton));
    public string SaveButton => Get(nameof(SaveButton));
    public string BrowseButton => Get(nameof(BrowseButton));
    public string OpenFolderButton => Get(nameof(OpenFolderButton));
    public string TrimToFitButton => Get(nameof(TrimToFitButton));
    public string AutoDetectButton => Get(nameof(AutoDetectButton));
    public string BackupButton => Get(nameof(BackupButton));
    public string RestoreButton => Get(nameof(RestoreButton));
    public string ExportButton => Get(nameof(ExportButton));
    public string ImportButton => Get(nameof(ImportButton));
    public string CreateButton => Get(nameof(CreateButton));
    public string DeleteButton => Get(nameof(DeleteButton));
    public string CopyCommandButton => Get(nameof(CopyCommandButton));

    public string PresetsTitle => Get(nameof(PresetsTitle));
    public string ConsoleProfileLabel => Get(nameof(ConsoleProfileLabel));
    public string ActivePresetLabel => Get(nameof(ActivePresetLabel));

    public string HomeSubtitle => Get(nameof(HomeSubtitle));
    public string HomePlaytimeLabel => Get(nameof(HomePlaytimeLabel));
    public string HomeLastSessionLabel => Get(nameof(HomeLastSessionLabel));
    public string HomeResetPlaytime => Get(nameof(HomeResetPlaytime));
    public string HomeVramCardTitle => Get(nameof(HomeVramCardTitle));
    public string HomeVramNote => Get(nameof(HomeVramNote));
    public string HomeHardwareTitle => Get(nameof(HomeHardwareTitle));
    public string HomePreflightTitle => Get(nameof(HomePreflightTitle));
    public string HomeQuickActionsTitle => Get(nameof(HomeQuickActionsTitle));
    public string HomeRenderResLabel => Get(nameof(HomeRenderResLabel));
    public string HomeOutputResLabel => Get(nameof(HomeOutputResLabel));
    public string HomeOpenSaves => Get(nameof(HomeOpenSaves));
    public string HomeOpenLogs => Get(nameof(HomeOpenLogs));
    public string HomeOpenCache => Get(nameof(HomeOpenCache));
    public string HomeMissingPathsBanner => Get(nameof(HomeMissingPathsBanner));

    public string GraphicsTitle => Get(nameof(GraphicsTitle));
    public string GraphicsSubtitle => Get(nameof(GraphicsSubtitle));
    public string InspectorTitle => Get(nameof(InspectorTitle));
    public string InspectorSelectHint => Get(nameof(InspectorSelectHint));
    public string InspectorFpsImpact => Get(nameof(InspectorFpsImpact));
    public string InspectorVramImpact => Get(nameof(InspectorVramImpact));
    public string InspectorLatencyImpact => Get(nameof(InspectorLatencyImpact));
    public string InspectorApplyTiming => Get(nameof(InspectorApplyTiming));
    public string InspectorEnvOverride => Get(nameof(InspectorEnvOverride));

    public string DisplayTitle => Get(nameof(DisplayTitle));
    public string DisplaySubtitle => Get(nameof(DisplaySubtitle));
    public string DisplayScreenSection => Get(nameof(DisplayScreenSection));
    public string DisplayAspectRatioLabel => Get(nameof(DisplayAspectRatioLabel));
    public string DisplayAspectRatioDesc => Get(nameof(DisplayAspectRatioDesc));
    public string DisplayMonitorLabel => Get(nameof(DisplayMonitorLabel));
    public string DisplayUltrawideLabel => Get(nameof(DisplayUltrawideLabel));
    public string DisplayHdrSection => Get(nameof(DisplayHdrSection));
    public string DisplayOverlaySection => Get(nameof(DisplayOverlaySection));
    public string DisplayInternalPreview => Get(nameof(DisplayInternalPreview));

    public string ControlsTitle => Get(nameof(ControlsTitle));
    public string ControlsSubtitle => Get(nameof(ControlsSubtitle));
    public string ControlsFixesSection => Get(nameof(ControlsFixesSection));
    public string ControlsSkipIntro => Get(nameof(ControlsSkipIntro));
    public string ControlsRainFix => Get(nameof(ControlsRainFix));
    public string ControlsParachuteGuard => Get(nameof(ControlsParachuteGuard));
    public string ControlsBindingsSection => Get(nameof(ControlsBindingsSection));
    public string ControlsKeybindsSection => Get(nameof(ControlsKeybindsSection));
    public string ControlsNoBindings => Get(nameof(ControlsNoBindings));
    public string ControlsDualSenseSection => Get(nameof(ControlsDualSenseSection));
    public string ControlsDsInput => Get(nameof(ControlsDsInput));
    public string ControlsDsTriggers => Get(nameof(ControlsDsTriggers));
    public string ControlsDsHaptics => Get(nameof(ControlsDsHaptics));

    public string ModsTitle => Get(nameof(ModsTitle));
    public string ModsSubtitle => Get(nameof(ModsSubtitle));
    public string ModsDisableNative => Get(nameof(ModsDisableNative));
    public string ModsProfileLabel => Get(nameof(ModsProfileLabel));
    public string ModsNewProfilePlaceholder => Get(nameof(ModsNewProfilePlaceholder));
    public string ModsEmptyTitle => Get(nameof(ModsEmptyTitle));
    public string ModsEmptyBody => Get(nameof(ModsEmptyBody));
    public string ModsErrorTitle => Get(nameof(ModsErrorTitle));

    public string SavesTitle => Get(nameof(SavesTitle));
    public string SavesSubtitle => Get(nameof(SavesSubtitle));
    public string ProfilesSectionTitle => Get(nameof(ProfilesSectionTitle));
    public string ProfilesNewPlaceholder => Get(nameof(ProfilesNewPlaceholder));
    public string ProfilesEmpty => Get(nameof(ProfilesEmpty));
    public string SavesActiveTitle => Get(nameof(SavesActiveTitle));
    public string SavesLinkBadge => Get(nameof(SavesLinkBadge));
    public string SavesBackupsTitle => Get(nameof(SavesBackupsTitle));
    public string SavesDiscoverTitle => Get(nameof(SavesDiscoverTitle));
    public string SavesEmptyTitle => Get(nameof(SavesEmptyTitle));
    public string SavesEmptyBody => Get(nameof(SavesEmptyBody));
    public string SavesBackupsEmpty => Get(nameof(SavesBackupsEmpty));

    public string SystemTitle => Get(nameof(SystemTitle));
    public string SystemSubtitle => Get(nameof(SystemSubtitle));
    public string SystemChecksTitle => Get(nameof(SystemChecksTitle));
    public string SystemCacheTitle => Get(nameof(SystemCacheTitle));
    public string SystemCompileThreads => Get(nameof(SystemCompileThreads));
    public string SystemPrepareMode => Get(nameof(SystemPrepareMode));
    public string SystemCompileOutput => Get(nameof(SystemCompileOutput));
    public string SystemCompileIdle => Get(nameof(SystemCompileIdle));
    public string SystemAdvancedTitle => Get(nameof(SystemAdvancedTitle));
    public string SystemDStorageGb => Get(nameof(SystemDStorageGb));
    public string SystemStreamBudget => Get(nameof(SystemStreamBudget));
    public string SystemSubrenderWorkers => Get(nameof(SystemSubrenderWorkers));
    public string SystemLazyPipelines => Get(nameof(SystemLazyPipelines));
    public string SystemGpuDiagnostics => Get(nameof(SystemGpuDiagnostics));
    public string SystemCustomEnvTitle => Get(nameof(SystemCustomEnvTitle));
    public string SystemEnvKeyPlaceholder => Get(nameof(SystemEnvKeyPlaceholder));
    public string SystemEnvValPlaceholder => Get(nameof(SystemEnvValPlaceholder));
    public string SystemLogsTitle => Get(nameof(SystemLogsTitle));
    public string SystemLogsEmpty => Get(nameof(SystemLogsEmpty));
    public string SystemCommandTitle => Get(nameof(SystemCommandTitle));

    public string SettingsTitle => Get(nameof(SettingsTitle));
    public string SettingsSubtitle => Get(nameof(SettingsSubtitle));
    public string SettingsAppearanceTitle => Get(nameof(SettingsAppearanceTitle));
    public string SettingsLanguageLabel => Get(nameof(SettingsLanguageLabel));
    public string SettingsThemeLabel => Get(nameof(SettingsThemeLabel));
    public string SettingsRememberWindow => Get(nameof(SettingsRememberWindow));
    public string SettingsAutoMinimize => Get(nameof(SettingsAutoMinimize));
    public string SettingsPathsTitle => Get(nameof(SettingsPathsTitle));
    public string SettingsGameDir => Get(nameof(SettingsGameDir));
    public string SettingsRuntimeExe => Get(nameof(SettingsRuntimeExe));
    public string SettingsDataDir => Get(nameof(SettingsDataDir));
    public string SettingsCacheDir => Get(nameof(SettingsCacheDir));
    public string SettingsBindingsPath => Get(nameof(SettingsBindingsPath));
    public string SettingsExtraModsDir => Get(nameof(SettingsExtraModsDir));
    public string SettingsAboutTitle => Get(nameof(SettingsAboutTitle));
    public string SettingsAboutBody => Get(nameof(SettingsAboutBody));

    public string SearchPlaceholder => Get(nameof(SearchPlaceholder));
    public string SearchNoResults => Get(nameof(SearchNoResults));
    public string RtSectionTitle => Get(nameof(RtSectionTitle));
    public string RtSectionSubtitle => Get(nameof(RtSectionSubtitle));
    public string UpdateSectionTitle => Get(nameof(UpdateSectionTitle));
    public string UpdateCheckButton => Get(nameof(UpdateCheckButton));
    public string UpdateCurrentVersion => Get(nameof(UpdateCurrentVersion));
    public string SettingsRunOobe => Get(nameof(SettingsRunOobe));
    public string SettingsAutoCheckUpdates => Get(nameof(SettingsAutoCheckUpdates));
}
