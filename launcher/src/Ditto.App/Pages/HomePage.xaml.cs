using System.ComponentModel;
using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Ditto.Core.Models;
using Ditto.Core.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ditto.App.Pages;

public sealed partial class HomePage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;

    public HomePage()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) =>
        {
            _vm.PropertyChanged += OnVmChanged;
            _vm.Loc.PropertyChanged += OnLocChanged;
            RefreshAll();
            UiMotionHelper.StaggerEntrance(LaunchCard, PresetsCard, VramCard, HardwareCard, PreflightCard);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => UpdatePresetIndicator(animate: false));
        };
        Unloaded += (_, _) =>
        {
            _vm.PropertyChanged -= OnVmChanged;
            _vm.Loc.PropertyChanged -= OnLocChanged;
        };
    }

    public void FocusSettingTarget(string targetKey)
    {
        if (targetKey == "home_vram")
        {
            SettingControlFactory.HighlightBorder(VramCard);
        }
        else if (targetKey == "home_launch")
        {
            SettingControlFactory.HighlightBorder(LaunchCard);
        }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.ActivePresetId):
                UpdatePresetButtons(animate: true);
                UiMotionHelper.FadeSlideIn(VramRangeTextBlock, fromY: 4, durationMs: 160);
                UiMotionHelper.FadeSlideIn(VramStatusTextBlock, fromY: 4, durationMs: 160);
                break;
            case nameof(MainViewModel.VramEstimate):
                UpdateVramBar();
                break;
            case nameof(MainViewModel.SystemSnapshot):
                UpdateSystemOverview();
                break;
            case nameof(MainViewModel.IsGameRunning):
            case nameof(MainViewModel.IsCompiling):
            case nameof(MainViewModel.PathsConfigured):
                UpdateLaunchControls();
                break;
        }
    }

    private void OnLocChanged(object? sender, PropertyChangedEventArgs e) => RefreshAll();

    private void RefreshAll()
    {
        UpdateLaunchControls();
        UpdatePresetLabels();
        UpdatePresetButtons(animate: false);
        UpdateVramBar();
        UpdateSystemOverview();
    }

    private void UpdateLaunchControls()
    {
        MissingPathBar.IsOpen = !_vm.PathsConfigured;
        StateBadge.Visibility = (!_vm.PathsConfigured || _vm.IsGameRunning || _vm.IsCompiling)
            ? Visibility.Visible
            : Visibility.Collapsed;
        AutoConfigBtn.Content = _vm.Loc.Get("AutoConfigButton");
        PlayText.Text = _vm.IsGameRunning ? _vm.Loc.StopButton : _vm.Loc.PlayButton;
        PlayIcon.Glyph = _vm.IsGameRunning ? "\uE71A" : "\uE768";
        QuickCompileText.Text = _vm.IsCompiling
            ? _vm.Loc.Get("LaunchCompiling")
            : _vm.Loc.Get("CompileButton");
    }

    private void UpdatePresetLabels()
    {
        PresetSSub.Text = _vm.Loc.IsChinese ? "8 GB / 低开销" : "8 GB / light";
        PresetXSub.Text = _vm.Loc.IsChinese ? "均衡 + RR" : "Balanced + RR";
        PresetXAdvSub.Text = _vm.Loc.IsChinese ? "超高反射 · 轻阴影" : "Ultra RT · light shadows";
        PresetProSub.Text = _vm.Loc.IsChinese ? "超高反射与阴影" : "Ultra RT & vol.";
    }

    private void UpdatePresetButtons(bool animate = false)
    {
        SetPresetButton(PresetSeriesSBtn, PresetSTitle, PresetSSub, PresetCatalog.SeriesSId);
        SetPresetButton(PresetSeriesXBtn, PresetXTitle, PresetXSub, PresetCatalog.SeriesXId);
        SetPresetButton(PresetSeriesXAdvBtn, PresetXAdvTitle, PresetXAdvSub, PresetCatalog.SeriesXAdvancedId);
        SetPresetButton(PresetPs5ProBtn, PresetProTitle, PresetProSub, PresetCatalog.Ps5ProId);
        UpdatePresetIndicator(animate);
    }

    private void PresetButtonsGrid_SizeChanged(object sender, SizeChangedEventArgs e) => UpdatePresetIndicator(animate: false);

    private void UpdatePresetIndicator(bool animate)
    {
        Button? activeBtn = _vm.ActivePresetId?.ToLowerInvariant() switch
        {
            PresetCatalog.SeriesSId => PresetSeriesSBtn,
            PresetCatalog.SeriesXId => PresetSeriesXBtn,
            PresetCatalog.SeriesXAdvancedId => PresetSeriesXAdvBtn,
            PresetCatalog.Ps5ProId => PresetPs5ProBtn,
            _ => null
        };
        if (activeBtn is null)
        {
            PresetActiveIndicator.Visibility = Visibility.Collapsed;
            return;
        }
        UiMotionHelper.ApplySlidingIndicator(PresetActiveIndicator, activeBtn, PresetButtonsGrid, animate, durationMs: 220);
    }

    private void SetPresetButton(Button btn, TextBlock title, TextBlock sub, string id)
    {
        var active = string.Equals(_vm.ActivePresetId, id, StringComparison.OrdinalIgnoreCase);
        var styleKey = active ? "DittoPresetSlotActiveButtonStyle" : "DittoPresetSlotButtonStyle";
        if (SettingControlFactory.GetStyle(styleKey) is Style style)
        {
            btn.Style = style;
        }
        if (active)
        {
            title.Foreground = new SolidColorBrush(Colors.White);
            sub.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xF0, 0xF1));
        }
        else
        {
            // Clear local Foreground so {ThemeResource} style updates cleanly on Light/Dark switch.
            title.ClearValue(TextBlock.ForegroundProperty);
            sub.ClearValue(TextBlock.ForegroundProperty);
        }
    }

    private void VramBarTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateVramBar();

    private void UpdateVramBar()
    {
        if (_vm.VramEstimate is { } vram && VramBarTrack.ActualWidth > 0)
        {
            var ratio = Math.Clamp(vram.MaxGb / Math.Max(1.0, vram.BudgetGb), 0.0, 1.0);
            UiMotionHelper.AnimateWidth(VramBarFill, VramBarTrack.ActualWidth * ratio, 260);
        }
    }

    private void UpdateSystemOverview()
    {
        if (_vm.SystemSnapshot is { } s)
        {
            var threadsLabel = _vm.Loc.IsChinese ? $"{s.LogicalCores} 线程" : $"{s.LogicalCores} threads";
            var freeLabel = _vm.Loc.IsChinese ? $"{s.AvailableRamGb:0.0} GB 可用" : $"{s.AvailableRamGb:0.0} GB free";
            var driverLabel = _vm.Loc.IsChinese ? $"驱动：{s.DriverVersion}" : $"Driver: {s.DriverVersion}";
            GpuLineText.Text = $"{s.GpuName} ({s.GpuVramGb:0.0} GB VRAM)";
            CpuLineText.Text = $"{s.CpuName} ({threadsLabel})";
            RamLineText.Text = $"{s.TotalRamGb:0.0} GB RAM ({freeLabel})";
            DriverLineText.Text = driverLabel;
            RenderPreflightChecks(s.Checks);
        }
        else
        {
            GpuLineText.Text = _vm.Loc.Get("MsgLoading");
            CpuLineText.Text = string.Empty;
            RamLineText.Text = string.Empty;
            DriverLineText.Text = string.Empty;
        }
    }

    private void RenderPreflightChecks(IReadOnlyList<HealthCheckItem> checks)
    {
        PreflightPanel.Children.Clear();
        foreach (var check in checks.Take(8))
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var glyph = check.Status switch { "ok" => "\uE73E", "warn" => "\uE7BA", _ => "\uE711" };
            var iconStyleKey = check.Status switch { "ok" => "DittoOkIconStyle", "warn" => "DittoWarnIconStyle", _ => "DittoErrIconStyle" };
            var icon = new FontIcon
            {
                Glyph = glyph,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 0, 0),
                Style = SettingControlFactory.GetStyle(iconStyleKey)
            };
            Grid.SetColumn(icon, 0);

            var sp = new StackPanel { Spacing = 1 };
            sp.Children.Add(new TextBlock
            {
                Text = _vm.Loc.Get(check.TitleKey),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Style = SettingControlFactory.GetStyle("DittoPrimaryTextStyle")
            });
            sp.Children.Add(new TextBlock
            {
                Text = check.Detail,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
            });
            Grid.SetColumn(sp, 1);

            grid.Children.Add(icon);
            grid.Children.Add(sp);

            if (check.ActionType == "runtimes")
            {
                var manageBtn = new Button
                {
                    Content = _vm.Loc.Get("RtGoManage"),
                    FontSize = 11,
                    Padding = new Thickness(8, 2, 8, 2),
                    VerticalAlignment = VerticalAlignment.Center
                };
                manageBtn.Click += (_, _) => App.MainWindowInstance?.NavigateTo("system", "runtime_libs");
                Grid.SetColumn(manageBtn, 2);
                grid.Children.Add(manageBtn);
            }

            PreflightPanel.Children.Add(grid);
        }
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsGameRunning) _vm.StopGame();
        else await _vm.LaunchGameAsync();
    }

    private async void QuickCompile_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsCompiling) _vm.CancelCompile();
        else
        {
            App.MainWindowInstance?.NavigateTo("system", "compile_section");
            await _vm.StartCompileAsync();
        }
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            _vm.ApplyPreset(id);
        }
    }

    private void AutoConfig_Click(object sender, RoutedEventArgs e) => _vm.ApplyAutoSettings();
    private void UndoPreset_Click(object sender, RoutedEventArgs e) => _vm.UndoPreset();
    private void TrimToFit_Click(object sender, RoutedEventArgs e) => _vm.ApplyTrimToFit();
    private async void RefreshSystem_Click(object sender, RoutedEventArgs e) => await _vm.RefreshSystemAsync();
    private async void ResetPlaytime_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title = _vm.Loc.Get("HomeResetPlaytimeConfirmTitle"),
            Content = _vm.Loc.Get("HomeResetPlaytimeConfirmBody"),
            PrimaryButtonText = _vm.Loc.Get("HomeResetPlaytime"),
            CloseButtonText = _vm.Loc.Get("CancelButton"),
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            _vm.ResetPlaytime();
        }
    }
    private void OpenSettings_Click(object sender, RoutedEventArgs e) => App.MainWindowInstance?.NavigateTo("settings");
    private void OpenSaves_Click(object sender, RoutedEventArgs e) => MainViewModel.OpenDirectoryInExplorer(_vm.ActiveSavesPath);
    private void OpenLogs_Click(object sender, RoutedEventArgs e) => MainViewModel.OpenDirectoryInExplorer(RuntimeLaunchBuilder.GetLogDirectory(_vm.Config));
    private void OpenCache_Click(object sender, RoutedEventArgs e) => MainViewModel.OpenDirectoryInExplorer(_vm.Config.Paths.CacheDir);
}
