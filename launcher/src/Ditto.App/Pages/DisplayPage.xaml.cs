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
            var isZh = _vm.Loc.IsChinese;
            var resItem = _vm.GetSetting("resolution");
            if (resItem is not null)
            {
                var (aspectRow, resRow) = BuildAspectAndResolutionRows(resItem, isZh, controlWidth: 238);
                DisplaySettingsPanel.Children.Add(aspectRow);
                DisplaySettingsPanel.Children.Add(resRow);
                _rowMap["aspect_ratio"] = aspectRow;
                _rowMap["resolution"] = resRow;
            }
            foreach (var key in ScreenKeys)
            {
                if (key == "resolution") continue;
                var item = _vm.GetSetting(key);
                if (item is null) continue;
                var row = SettingControlFactory.CreateSettingRow(_vm, item, includeDescription: true, controlWidth: 238);
                DisplaySettingsPanel.Children.Add(row);
                _rowMap[key] = row;
            }

            OverlaySettingsPanel.Children.Clear();
            foreach (var key in OverlayKeys)
            {
                var item = _vm.GetSetting(key);
                if (item is null) continue;
                var row = SettingControlFactory.CreateSettingRow(_vm, item, includeDescription: true, controlWidth: 168);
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

    private (Border AspectRow, Border ResolutionRow) BuildAspectAndResolutionRows(
        SettingItemViewModel resItem, bool isZh, double controlWidth)
    {
        var syncing = false;
        var aspectOptions = SettingValueFormatter.AspectRatioChoices
            .Select(r => new SettingChoiceOption(r, SettingValueFormatter.FormatAspectRatio(r, isZh)))
            .ToList();

        var initialRatio = SettingValueFormatter.GetAspectRatioCategory(resItem.Value);
        var aspectCombo = new ComboBox
        {
            ItemsSource = aspectOptions,
            SelectedItem = aspectOptions.FirstOrDefault(o => string.Equals(o.RawValue, initialRatio, StringComparison.OrdinalIgnoreCase)) ?? aspectOptions[0],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };

        var resCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };

        void RefreshResChoices(string ratio, string? preferredValue)
        {
            var filtered = SettingValueFormatter.FilterResolutionsByAspect(resItem.Choices, ratio);
            var options = filtered
                .Select(r => new SettingChoiceOption(r, SettingValueFormatter.FormatValue("resolution", r, isZh)))
                .ToList();
            resCombo.ItemsSource = options;
            resCombo.SelectedItem = options.FirstOrDefault(o => string.Equals(o.RawValue, preferredValue, StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault();
        }

        RefreshResChoices(initialRatio, resItem.Value);

        aspectCombo.SelectionChanged += (_, _) =>
        {
            if (syncing || aspectCombo.SelectedItem is not SettingChoiceOption opt) return;
            syncing = true;
            try
            {
                var nextRes = SettingValueFormatter.PickClosestResolutionForAspect(resItem.Value, opt.RawValue);
                RefreshResChoices(opt.RawValue, nextRes);
                if (!string.Equals(resItem.Value, nextRes, StringComparison.OrdinalIgnoreCase))
                {
                    resItem.Value = nextRes;
                }
            }
            finally
            {
                syncing = false;
            }
        };

        resCombo.SelectionChanged += (_, _) =>
        {
            if (syncing || resCombo.SelectedItem is not SettingChoiceOption opt) return;
            syncing = true;
            try
            {
                resItem.Value = opt.RawValue;
                if (aspectCombo.SelectedItem is SettingChoiceOption curAspect && curAspect.RawValue == "all")
                {
                    // Keep All selected when browsing every resolution.
                }
            }
            finally
            {
                syncing = false;
            }
        };

        resItem.PropertyChanged += (_, args) =>
        {
            if (syncing || args.PropertyName != nameof(SettingItemViewModel.Value)) return;
            syncing = true;
            try
            {
                var nextRatio = SettingValueFormatter.GetAspectRatioCategory(resItem.Value);
                var curAspect = (aspectCombo.SelectedItem as SettingChoiceOption)?.RawValue ?? "all";
                if (curAspect != "all" && !string.Equals(curAspect, nextRatio, StringComparison.OrdinalIgnoreCase))
                {
                    aspectCombo.SelectedItem = aspectOptions.FirstOrDefault(o => string.Equals(o.RawValue, nextRatio, StringComparison.OrdinalIgnoreCase)) ?? aspectOptions[0];
                    RefreshResChoices(nextRatio, resItem.Value);
                }
                else
                {
                    RefreshResChoices(curAspect, resItem.Value);
                }
            }
            finally
            {
                syncing = false;
            }
        };

        var aspectRow = BuildCustomRow(_vm.Loc.DisplayAspectRatioLabel, _vm.Loc.DisplayAspectRatioDesc, aspectCombo, controlWidth);
        var resRow = BuildCustomRow(resItem.Label, resItem.Description, resCombo, controlWidth);
        return (aspectRow, resRow);
    }

    private static Border BuildCustomRow(string label, string description, FrameworkElement control, double controlWidth)
    {
        var container = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(-8, 0, -8, 0),
            BorderThickness = new Thickness(1),
            BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        var row = new Grid { ColumnSpacing = 14, MinHeight = 36 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(controlWidth) });

        var sp = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            Style = SettingControlFactory.GetStyle("DittoPrimaryTextStyle")
        });
        sp.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
        });

        Grid.SetColumn(sp, 0);
        Grid.SetColumn(control, 1);
        row.Children.Add(sp);
        row.Children.Add(control);
        container.Child = row;
        return container;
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
