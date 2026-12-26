using Ditto.App.ViewModels;
using Ditto.Core.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Ditto.App.Helpers;

public interface ISearchTargetPage
{
    void FocusSettingTarget(string targetKey);
}

public static class SettingControlFactory
{
    public static Style? GetStyle(string key) =>
        Application.Current.Resources.TryGetValue(key, out var obj) ? obj as Style : null;

    /// <summary>
    /// Resolves a ThemeDictionary brush for the active RequestedTheme/ActualTheme of <paramref name="scope"/>.
    /// Prefer setting XAML <see cref="Style"/>s that use {ThemeResource} whenever possible.
    /// </summary>
    public static Brush ResolveThemeBrush(FrameworkElement? scope, string key)
    {
        var theme = scope?.ActualTheme ?? ElementTheme.Light;
        var dictKey = theme == ElementTheme.Dark ? "Dark" : "Light";
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(dictKey, out var dObj) &&
            dObj is ResourceDictionary dict &&
            dict.TryGetValue(key, out var bObj) &&
            bObj is Brush themeBrush)
        {
            return themeBrush;
        }
        return Application.Current.Resources.TryGetValue(key, out var obj) && obj is Brush b
            ? b
            : new SolidColorBrush(Colors.Transparent);
    }

    public static Border CreateSettingRow(
        MainViewModel vm,
        SettingItemViewModel item,
        bool includeDescription,
        double controlWidth = 220,
        bool clickableLabelInspect = false)
    {
        var isZh = vm.Loc.IsChinese;
        var container = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(-8, 0, -8, 0),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Colors.Transparent),
            Background = new SolidColorBrush(Colors.Transparent),
            BackgroundTransition = new BrushTransition { Duration = TimeSpan.FromMilliseconds(140) }
        };

        var row = new Grid { ColumnSpacing = 14, MinHeight = 36 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(controlWidth) });

        FrameworkElement leftElement;
        if (clickableLabelInspect)
        {
            leftElement = new TextBlock
            {
                Text = item.Label,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Style = GetStyle("DittoPrimaryTextStyle")
            };
            container.SetValue(AutomationProperties.NameProperty, item.Label);
            container.PointerEntered += (_, _) =>
                container.Background = ResolveThemeBrush(container, "DittoSubCardBrush");
            container.PointerExited += (_, _) =>
                container.Background = new SolidColorBrush(Colors.Transparent);
            container.PointerPressed += (_, _) =>
                vm.InspectedSetting = item.Definition;
        }
        else
        {
            var sp = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = item.Label,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap,
                Style = GetStyle("DittoPrimaryTextStyle")
            });
            if (includeDescription)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = item.Description,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Style = GetStyle("DittoSecondaryTextStyle")
                });
            }
            leftElement = sp;
        }

        Grid.SetColumn(leftElement, 0);
        row.Children.Add(leftElement);

        FrameworkElement control = SettingValueFormatter.IsSliderSetting(item.Key)
            ? BuildSliderControl(vm, item, isZh)
            : BuildComboControl(vm, item, isZh);

        Grid.SetColumn(control, 1);
        row.Children.Add(control);

        container.Child = row;
        return container;
    }

    public static FrameworkElement BuildSliderControl(MainViewModel vm, SettingItemViewModel item, bool isZh)
    {
        var choices = item.Choices;
        var currentIndex = FindChoiceIndex(choices, item.Value);
        var syncing = false;

        var host = new Grid { ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });

        var slider = new Slider
        {
            Minimum = 0,
            Maximum = Math.Max(0, choices.Length - 1),
            StepFrequency = 1,
            SnapsTo = SliderSnapsTo.StepValues,
            Value = currentIndex,
            IsThumbToolTipEnabled = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        slider.SetValue(AutomationProperties.NameProperty, item.Label);

        var readout = new TextBlock
        {
            Text = SettingValueFormatter.FormatValue(item.Key, choices[currentIndex], isZh),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Style = GetStyle("DittoPrimaryTextStyle")
        };

        slider.GotFocus += (_, _) => vm.InspectedSetting = item.Definition;
        slider.ValueChanged += (_, args) =>
        {
            if (syncing) return;
            var idx = Math.Clamp((int)Math.Round(args.NewValue), 0, choices.Length - 1);
            var raw = choices[idx];
            readout.Text = SettingValueFormatter.FormatValue(item.Key, raw, isZh);
            syncing = true;
            try
            {
                item.Value = raw;
            }
            finally
            {
                syncing = false;
            }
        };

        item.PropertyChanged += (_, args) =>
        {
            if (syncing || args.PropertyName != nameof(SettingItemViewModel.Value)) return;
            syncing = true;
            try
            {
                var idx = FindChoiceIndex(choices, item.Value);
                if (Math.Abs(slider.Value - idx) > 0.01) slider.Value = idx;
                readout.Text = SettingValueFormatter.FormatValue(item.Key, choices[idx], isZh);
            }
            finally
            {
                syncing = false;
            }
        };

        Grid.SetColumn(slider, 0);
        Grid.SetColumn(readout, 1);
        host.Children.Add(slider);
        host.Children.Add(readout);
        return host;
    }

    public static FrameworkElement BuildComboControl(MainViewModel vm, SettingItemViewModel item, bool isZh)
    {
        var options = SettingValueFormatter.BuildChoices(item.Definition, isZh);
        var syncing = false;

        var combo = new ComboBox
        {
            ItemsSource = options,
            SelectedItem = options.FirstOrDefault(o => string.Equals(o.RawValue, item.Value, StringComparison.OrdinalIgnoreCase)) ?? options[0],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        combo.SetValue(AutomationProperties.NameProperty, item.Label);

        combo.GotFocus += (_, _) => vm.InspectedSetting = item.Definition;
        combo.SelectionChanged += (_, _) =>
        {
            if (syncing || combo.SelectedItem is not SettingChoiceOption opt) return;
            syncing = true;
            try
            {
                item.Value = opt.RawValue;
            }
            finally
            {
                syncing = false;
            }
        };

        item.PropertyChanged += (_, args) =>
        {
            if (syncing || args.PropertyName != nameof(SettingItemViewModel.Value)) return;
            syncing = true;
            try
            {
                var match = options.FirstOrDefault(o => string.Equals(o.RawValue, item.Value, StringComparison.OrdinalIgnoreCase)) ?? options[0];
                if (!ReferenceEquals(combo.SelectedItem, match))
                {
                    combo.SelectedItem = match;
                }
            }
            finally
            {
                syncing = false;
            }
        };

        return combo;
    }

    public static void HighlightBorder(Border target)
    {
        target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true, VerticalAlignmentRatio = 0.35 });
        var prevBorderBrush = target.BorderBrush;
        var prevBackground = target.Background;
        var prevBorderValue = target.ReadLocalValue(Border.BorderBrushProperty);
        var prevBgValue = target.ReadLocalValue(Border.BackgroundProperty);

        target.BorderBrush = ResolveThemeBrush(target, "DittoAccentBrush");
        target.Background = ResolveThemeBrush(target, "DittoAccentSoftBrush");

        var timer = target.DispatcherQueue?.CreateTimer();
        if (timer is null) return;
        timer.Interval = TimeSpan.FromMilliseconds(1800);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (prevBorderValue == DependencyProperty.UnsetValue)
                target.ClearValue(Border.BorderBrushProperty);
            else
                target.BorderBrush = prevBorderBrush;

            if (prevBgValue == DependencyProperty.UnsetValue)
                target.ClearValue(Border.BackgroundProperty);
            else
                target.Background = prevBackground;
        };
        timer.Start();
    }

    public static void ApplyPresetButtonVisual(Button button, bool isActive)
    {
        var styleKey = isActive ? "DittoPresetActiveButtonStyle" : "DittoPresetButtonStyle";
        if (GetStyle(styleKey) is Style style)
        {
            button.Style = style;
        }
    }

    private static int FindChoiceIndex(string[] choices, string value)
    {
        for (var i = 0; i < choices.Length; i++)
        {
            if (string.Equals(choices[i], value, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return 0;
    }
}
