using System.ComponentModel;
using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Ditto.Core.Models;
using Ditto.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Ditto.App.Pages;

public sealed partial class SettingsPage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;
    private bool _loading;

    public SettingsPage()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged += OnLocChanged;
            _vm.PropertyChanged += OnVmChanged;
            RefreshView();
            UiMotionHelper.StaggerEntrance(AppearanceCard, AboutCard, PathsCard);
        };
        Unloaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged -= OnLocChanged;
            _vm.PropertyChanged -= OnVmChanged;
        };
    }

    public void FocusSettingTarget(string targetKey)
    {
        var card = targetKey switch
        {
            "appearance" => AppearanceCard,
            "paths_section" => PathsCard,
            "about_section" => AboutCard,
            _ => null
        };
        if (card is not null)
        {
            SettingControlFactory.HighlightBorder(card);
        }
    }

    private void OnLocChanged(object? sender, PropertyChangedEventArgs e) => RefreshView();

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.UpdateResult)
            or nameof(MainViewModel.IsCheckingUpdates)
            or nameof(MainViewModel.IsDownloadingUpdate)
            or nameof(MainViewModel.UpdateDownloadPercent)
            or nameof(MainViewModel.UpdateStageText))
        {
            UpdateReleaseButtons();
        }
    }

    private void RefreshView()
    {
        _loading = true;
        try
        {
            var isZh = _vm.Loc.IsChinese;
            var onText = _vm.Loc.Get("ToggleOn");
            var offText = _vm.Loc.Get("ToggleOff");
            RememberWindowToggle.OnContent = AutoMinimizeToggle.OnContent = AutoCheckUpdatesToggle.OnContent = onText;
            RememberWindowToggle.OffContent = AutoMinimizeToggle.OffContent = AutoCheckUpdatesToggle.OffContent = offText;

            foreach (ComboBoxItem item in LangCombo.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag?.ToString(), _vm.Loc.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
                {
                    LangCombo.SelectedItem = item;
                    break;
                }
            }

            var themeOptions = new[] { "System", "Light", "Dark" }
                .Select(raw => new SettingChoiceOption(raw, SettingValueFormatter.FormatTheme(raw, isZh)))
                .ToList();
            ThemeCombo.ItemsSource = themeOptions;
            ThemeCombo.SelectedItem = themeOptions.FirstOrDefault(o => string.Equals(o.RawValue, _vm.Config.Theme.ToString(), StringComparison.OrdinalIgnoreCase)) ?? themeOptions[0];

            RememberWindowToggle.IsOn = _vm.Config.RememberWindowState;
            AutoMinimizeToggle.IsOn = _vm.Config.Launch.AutoMinimize;
            AutoCheckUpdatesToggle.IsOn = _vm.Config.AutoCheckUpdates;

            GameDirBox.Text = _vm.Config.Paths.GameDir;
            RuntimeExeBox.Text = _vm.Config.Paths.RuntimeExe;
            DataDirBox.Text = _vm.Config.Paths.DataDir;
            CacheDirBox.Text = _vm.Config.Paths.CacheDir;
            BindingsPathBox.Text = _vm.Config.Paths.BindingsPath;
            ExtraModsBox.Text = _vm.Config.Paths.ExtraModsDir;

            UpdateReleaseButtons();
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateReleaseButtons()
    {
        var res = _vm.UpdateResult;
        CheckUpdatesBtn.IsEnabled = !_vm.IsCheckingUpdates && !_vm.IsDownloadingUpdate;
        OpenReleaseBtn.Content = _vm.Loc.Get("UpdateOpenRelease");
        OpenReleaseBtn.Visibility = res?.ReleaseUrl is { Length: > 0 } && res.Status != UpdateCheckStatus.Error
            ? Visibility.Visible
            : Visibility.Collapsed;
        InstallUpdateBtn.Content = _vm.Loc.Get("UpdateInstallButton");
        InstallUpdateBtn.Visibility = res?.Status == UpdateCheckStatus.UpdateAvailable && res.AssetDownloadUrl is { Length: > 0 }
            ? Visibility.Visible
            : Visibility.Collapsed;
        InstallUpdateBtn.IsEnabled = !_vm.IsDownloadingUpdate;
        SettingsUpdateProgressPanel.Visibility = _vm.IsDownloadingUpdate ? Visibility.Visible : Visibility.Collapsed;
        SettingsUpdateStageText.Text = _vm.UpdateStageText;
        SettingsUpdateProgressBar.Value = _vm.UpdateDownloadPercent;
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await _vm.CheckForUpdatesAsync(showToast: true, showPopupIfAvailable: true);

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e) => await _vm.InstallUpdateAsync();

    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.UpdateResult?.ReleaseUrl is { Length: > 0 } url) MainViewModel.OpenUri(url);
    }

    private void RunOobe_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.ShowOobe();
    }

    private void LangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LangCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.SetLanguage(tag);
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeCombo.SelectedItem is not SettingChoiceOption opt) return;
        if (Enum.TryParse<AppThemePreference>(opt.RawValue, out var pref))
        {
            _vm.SetTheme(pref);
        }
    }

    private void BehaviorToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.Config.RememberWindowState = RememberWindowToggle.IsOn;
        _vm.Config.Launch.AutoMinimize = AutoMinimizeToggle.IsOn;
        _vm.Config.AutoCheckUpdates = AutoCheckUpdatesToggle.IsOn;
        _vm.SaveConfig();
    }

    private void PathsBox_LostFocus(object sender, RoutedEventArgs e) => ApplyPathsFromBoxes();

    private void ApplyPathsFromBoxes()
    {
        if (_loading) return;
        _vm.Config.Paths.GameDir = GameDirBox.Text.Trim();
        _vm.Config.Paths.RuntimeExe = RuntimeExeBox.Text.Trim();
        _vm.Config.Paths.DataDir = DataDirBox.Text.Trim();
        _vm.Config.Paths.CacheDir = CacheDirBox.Text.Trim();
        _vm.Config.Paths.BindingsPath = BindingsPathBox.Text.Trim();
        _vm.Config.Paths.ExtraModsDir = ExtraModsBox.Text.Trim();
        _vm.SaveConfig();
        _vm.ReloadSettingsAndBindings();
        _vm.RefreshMods();
        _vm.RefreshSaves();
        _vm.RefreshLogs();
        _vm.RefreshRuntimeLibraries();
        _ = _vm.RefreshSystemAsync();
    }

    private void AutoDetect_Click(object sender, RoutedEventArgs e)
    {
        _vm.AutoDetectPaths();
        RefreshView();
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, App.MainWindowInstance.WindowHandle);
        }
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    private async Task<string?> PickFileAsync(params string[] extensions)
    {
        var picker = new FileOpenPicker();
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, App.MainWindowInstance.WindowHandle);
        }
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async void BrowseGameDir_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (path is not null) { GameDirBox.Text = path; ApplyPathsFromBoxes(); }
    }

    private async void BrowseRuntimeExe_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFileAsync(".exe");
        if (path is not null) { RuntimeExeBox.Text = path; ApplyPathsFromBoxes(); }
    }

    private async void BrowseDataDir_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (path is not null) { DataDirBox.Text = path; ApplyPathsFromBoxes(); }
    }

    private async void BrowseCacheDir_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (path is not null) { CacheDirBox.Text = path; ApplyPathsFromBoxes(); }
    }

    private async void BrowseBindings_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFileAsync(".ini");
        if (path is not null) { BindingsPathBox.Text = path; ApplyPathsFromBoxes(); }
    }

    private async void BrowseExtraMods_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (path is not null) { ExtraModsBox.Text = path; ApplyPathsFromBoxes(); }
    }
}
