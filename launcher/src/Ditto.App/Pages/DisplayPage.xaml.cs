using System.ComponentModel;
using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Ditto.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Ditto.App.Pages;

public sealed partial class DisplayPage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;
    private readonly Dictionary<string, Border> _rowMap = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] ScreenKeys = ["resolution", "display_mode", "hdr", "frame_rate", "gamma", "frame_pacing"];
    private static readonly string[] OverlayKeys = ["perf_overlay", "panel_scale", "panel_side", "perf_alerts"];
    private bool _loading;

    public DisplayPage()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged += OnLocChanged;
            _vm.PropertyChanged += OnVmChanged;
            BuildUi();
            UiMotionHelper.StaggerEntrance(ScreenCard, MonitorCard, OverlayCard);
        };
        Unloaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged -= OnLocChanged;
            _vm.PropertyChanged -= OnVmChanged;
        };
    }

    public void FocusSettingTarget(string targetKey)
    {
        if (targetKey == "target_monitor")
        {
            SettingControlFactory.HighlightBorder(MonitorRow);
            return;
        }
        if (targetKey == "ultrawide")
        {
            SettingControlFactory.HighlightBorder(UltrawideRow);
            return;
        }
        if (_rowMap.TryGetValue(targetKey, out var row))
        {
            SettingControlFactory.HighlightBorder(row);
        }
    }

    private void OnLocChanged(object? sender, PropertyChangedEventArgs e) => BuildUi();

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SystemSnapshot))
        {
            PopulateMonitorCombo();
        }
    }

    private void BuildUi()
    {
        _loading = true;
        try
        {
            _rowMap.Clear();
            DisplaySettingsPanel.Children.Clear();
            foreach (var key in ScreenKeys)
            {
                var item = _vm.GetSetting(key);
                if (item is null) continue;
                var row = SettingControlFactory.CreateSettingRow(_vm, item, includeDescription: true, controlWidth: 176);
                DisplaySettingsPanel.Children.Add(row);
                _rowMap[key] = row;
            }

            OverlaySettingsPanel.Children.Clear();
            foreach (var key in OverlayKeys)
            {
                var item = _vm.GetSetting(key);
                if (item is null) continue;
                var row = SettingControlFactory.CreateSettingRow(_vm, item, includeDescription: true, controlWidth: 176);
                OverlaySettingsPanel.Children.Add(row);
                _rowMap[key] = row;
            }

            PopulateMonitorCombo();
            UltrawideToggle.OnContent = _vm.Loc.Get("ToggleOn");
            UltrawideToggle.OffContent = _vm.Loc.Get("ToggleOff");
            UltrawideToggle.IsOn = _vm.Config.Launch.Ultrawide;
        }
        finally
        {
            _loading = false;
        }
    }

    private void PopulateMonitorCombo()
    {
        var wasLoading = _loading;
        _loading = true;
        try
        {
            var isZh = _vm.Loc.IsChinese;
            var monitors = _vm.SystemSnapshot?.Monitors ?? [];
            var options = new List<SettingChoiceOption>
            {
                new("last", SettingValueFormatter.FormatMonitorChoice("last", monitors, isZh)),
                new("primary", SettingValueFormatter.FormatMonitorChoice("primary", monitors, isZh))
            };
            foreach (var m in monitors)
            {
                options.Add(new SettingChoiceOption(m.DeviceName, SettingValueFormatter.FormatMonitorChoice(m.DeviceName, monitors, isZh)));
            }

            MonitorCombo.ItemsSource = options;
            var currentMon = _vm.Config.Launch.GameDisplay;
            MonitorCombo.SelectedItem = options.FirstOrDefault(o => string.Equals(o.RawValue, currentMon, StringComparison.OrdinalIgnoreCase)) ?? options[0];
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private void MonitorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MonitorCombo.SelectedItem is not SettingChoiceOption opt) return;
        _vm.Config.Launch.GameDisplay = opt.RawValue;
        _vm.SaveConfig();
    }

    private void UltrawideToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.Config.Launch.Ultrawide = UltrawideToggle.IsOn;
        _vm.SaveConfig();
    }
}
