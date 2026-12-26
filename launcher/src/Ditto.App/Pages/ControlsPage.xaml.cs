using System.ComponentModel;
using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Ditto.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Ditto.App.Pages;

public sealed partial class ControlsPage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;
    private readonly Dictionary<string, Border> _rowMap = new(StringComparer.OrdinalIgnoreCase);
    private bool _loading;

    public ControlsPage()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged += OnLocChanged;
            BuildUi();
            UiMotionHelper.StaggerEntrance(FixesCard, DualSenseCard, BindingsCard, ActionBindingsCard);
        };
        Unloaded += (_, _) => _vm.Loc.PropertyChanged -= OnLocChanged;
    }

    public void FocusSettingTarget(string targetKey)
    {
        switch (targetKey)
        {
            case "skip_intro":
                SettingControlFactory.HighlightBorder(SkipIntroRow);
                return;
            case "rain_fix":
                SettingControlFactory.HighlightBorder(RainFixRow);
                return;
            case "parachute_guard":
                SettingControlFactory.HighlightBorder(ParachuteRow);
                return;
            case "dualsense_section":
                SettingControlFactory.HighlightBorder(DualSenseCard);
                return;
            case "key_bindings":
                SettingControlFactory.HighlightBorder(BindingsCard);
                return;
        }

        if (_rowMap.TryGetValue(targetKey, out var row))
        {
            SettingControlFactory.HighlightBorder(row);
        }
    }

    private void OnLocChanged(object? sender, PropertyChangedEventArgs e) => BuildUi();

    private void BuildUi()
    {
        _loading = true;
        try
        {
            var isZh = _vm.Loc.IsChinese;
            var onText = _vm.Loc.Get("ToggleOn");
            var offText = _vm.Loc.Get("ToggleOff");

            SkipIntroToggle.OnContent = RainFixToggle.OnContent = ParachuteToggle.OnContent = DsTriggersToggle.OnContent = DsHapticsToggle.OnContent = onText;
            SkipIntroToggle.OffContent = RainFixToggle.OffContent = ParachuteToggle.OffContent = DsTriggersToggle.OffContent = DsHapticsToggle.OffContent = offText;

            SkipIntroToggle.IsOn = _vm.Config.Launch.SkipIntro;
            RainFixToggle.IsOn = _vm.Config.Launch.RainFix;
            ParachuteToggle.IsOn = _vm.Config.Launch.ParachuteGuard;
            DsTriggersToggle.IsOn = _vm.Config.Launch.DualSenseTriggers;
            DsHapticsToggle.IsOn = _vm.Config.Launch.DualSenseHaptics;

            var inputOptions = new[] { "auto", "native", "sdl" }
                .Select(raw => new SettingChoiceOption(raw, SettingValueFormatter.FormatDualSenseInput(raw, isZh)))
                .ToList();
            DsInputCombo.ItemsSource = inputOptions;
            DsInputCombo.SelectedItem = inputOptions.FirstOrDefault(o => string.Equals(o.RawValue, _vm.Config.Launch.DualSenseInput, StringComparison.OrdinalIgnoreCase)) ?? inputOptions[0];

            DsSpeakerCombo.Header = _vm.Loc.Get("ControlsDsSpeaker");
            var speakerOptions = new[] { "both", "pad", "off" }
                .Select(raw => new SettingChoiceOption(raw, SettingValueFormatter.FormatDualSenseSpeaker(raw, isZh)))
                .ToList();
            DsSpeakerCombo.ItemsSource = speakerOptions;
            DsSpeakerCombo.SelectedItem = speakerOptions.FirstOrDefault(o => string.Equals(o.RawValue, _vm.Config.Launch.DualSenseSpeaker, StringComparison.OrdinalIgnoreCase)) ?? speakerOptions[0];

            DsSpeakerVolHeader.Text = _vm.Loc.Get("ControlsDsSpeakerVol");
            DsSpeakerVolSlider.Value = Math.Clamp(_vm.Config.Launch.DualSenseSpeakerVolume, 10, 100);
            DsSpeakerVolReadout.Text = $"{(int)DsSpeakerVolSlider.Value}%";

            _rowMap.Clear();
            CameraSettingsPanel.Children.Clear();
            foreach (var key in new[] { "first_person", "first_person_fov" })
            {
                var setting = _vm.GetSetting(key);
                if (setting is null) continue;
                var row = SettingControlFactory.CreateSettingRow(_vm, setting, includeDescription: false, controlWidth: 196);
                CameraSettingsPanel.Children.Add(row);
                _rowMap[key] = row;
            }

            MissingBindingsBar.IsOpen = !_vm.BindingsFileExists;
            BuildBindingRows(CoreBindingsPanel, _vm.CoreBindingRows);
            BuildBindingRows(ActionBindingsPanel, _vm.ActionBindingRows);
        }
        finally
        {
            _loading = false;
        }
    }

    private void BuildBindingRows(StackPanel panel, IEnumerable<KeyBindingRow> rows)
    {
        panel.Children.Clear();
        var placeholder = _vm.Loc.IsChinese ? "未绑定" : "Unbound";
        foreach (var rowModel in rows)
        {
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = new TextBlock { Text = rowModel.Key, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var box = new TextBox { Text = rowModel.Value, PlaceholderText = placeholder };
            box.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, rowModel.Key);
            box.LostFocus += (_, _) =>
            {
                if (!_loading) rowModel.Value = box.Text.Trim();
            };
            Grid.SetColumn(box, 1);

            grid.Children.Add(label);
            grid.Children.Add(box);
            panel.Children.Add(grid);
        }
    }

    private void LaunchToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.Config.Launch.SkipIntro = SkipIntroToggle.IsOn;
        _vm.Config.Launch.RainFix = RainFixToggle.IsOn;
        _vm.Config.Launch.ParachuteGuard = ParachuteToggle.IsOn;
        _vm.Config.Launch.DualSenseTriggers = DsTriggersToggle.IsOn;
        _vm.Config.Launch.DualSenseHaptics = DsHapticsToggle.IsOn;
        _vm.SaveConfig();
    }

    private void DsInputCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DsInputCombo.SelectedItem is not SettingChoiceOption opt) return;
        _vm.Config.Launch.DualSenseInput = opt.RawValue;
        _vm.SaveConfig();
    }

    private void DsSpeakerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DsSpeakerCombo.SelectedItem is not SettingChoiceOption opt) return;
        _vm.Config.Launch.DualSenseSpeaker = opt.RawValue;
        _vm.SaveConfig();
    }

    private void DsSpeakerVolSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (DsSpeakerVolReadout is null) return;
        var vol = Math.Clamp((int)Math.Round(e.NewValue), 10, 100);
        DsSpeakerVolReadout.Text = $"{vol}%";
        if (_loading) return;
        _vm.Config.Launch.DualSenseSpeakerVolume = vol;
        _vm.SaveConfig();
    }
}
