using System.ComponentModel;
using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Ditto.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Ditto.App.Pages;

public sealed partial class GraphicsPage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;
    private readonly Dictionary<string, (Border Row, Expander? ParentExpander)> _rowMap = new(StringComparer.OrdinalIgnoreCase);

    private static readonly (string Key, string TitleKey)[] Categories =
    [
        ("upscaling", "CatUpscaling"),
        ("rt", "CatRt"),
        ("textures", "CatTextures"),
        ("effects", "CatEffects"),
        ("engine", "CatEngine")
    ];

    public GraphicsPage()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged += OnLocChanged;
            _vm.PropertyChanged += OnVmChanged;
            BuildCategories();
            UpdatePresetButtons();
        };
        Unloaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged -= OnLocChanged;
            _vm.PropertyChanged -= OnVmChanged;
        };
    }

    public void FocusSettingTarget(string targetKey)
    {
        if (targetKey == "preset_strip")
        {
            SettingControlFactory.HighlightBorder(PresetStripCard);
            return;
        }

        if (_rowMap.TryGetValue(targetKey, out var entry))
        {
            if (entry.ParentExpander is not null && !entry.ParentExpander.IsExpanded)
            {
                entry.ParentExpander.IsExpanded = true;
            }
            var item = _vm.GetSetting(targetKey);
            if (item is not null) _vm.InspectedSetting = item.Definition;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                SettingControlFactory.HighlightBorder(entry.Row);
            });
        }
    }

    private void OnLocChanged(object? sender, PropertyChangedEventArgs e)
    {
        BuildCategories();
        UpdatePresetButtons();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActivePresetId))
        {
            UpdatePresetButtons();
        }
    }

    private void UpdatePresetButtons()
    {
        AutoConfigBtn.Content = _vm.Loc.Get("AutoConfigShortButton");
        BtnCustom.Content = _vm.Loc.Get("PresetCustomLabel");

        SettingControlFactory.ApplyPresetButtonVisual(BtnSeriesS, string.Equals(_vm.ActivePresetId, PresetCatalog.SeriesSId, StringComparison.OrdinalIgnoreCase));
        SettingControlFactory.ApplyPresetButtonVisual(BtnSeriesX, string.Equals(_vm.ActivePresetId, PresetCatalog.SeriesXId, StringComparison.OrdinalIgnoreCase));
        SettingControlFactory.ApplyPresetButtonVisual(BtnSeriesXAdv, string.Equals(_vm.ActivePresetId, PresetCatalog.SeriesXAdvancedId, StringComparison.OrdinalIgnoreCase));
        SettingControlFactory.ApplyPresetButtonVisual(BtnPs5Pro, string.Equals(_vm.ActivePresetId, PresetCatalog.Ps5ProId, StringComparison.OrdinalIgnoreCase));
        SettingControlFactory.ApplyPresetButtonVisual(BtnCustom, string.Equals(_vm.ActivePresetId, PresetCatalog.CustomId, StringComparison.OrdinalIgnoreCase));
    }

    private void BuildCategories()
    {
        CategoriesPanel.Children.Clear();
        _rowMap.Clear();

        foreach (var (catKey, titleKey) in Categories)
        {
            var items = _vm.GetSettingsByCategory(catKey).ToList();
            if (items.Count == 0) continue;

            var stack = new StackPanel { Spacing = 6 };
            Expander? expander = null;

            if (catKey != "engine")
            {
                stack.Children.Add(new TextBlock
                {
                    Text = _vm.Loc.Get(titleKey),
                    Style = Application.Current.Resources["DittoSectionHeaderStyle"] as Style,
                    Margin = new Thickness(0, 0, 0, 4)
                });
            }
            else
            {
                expander = new Expander
                {
                    Header = $"{_vm.Loc.Get(titleKey)} ({items.Count})",
                    IsExpanded = false,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = stack
                };
            }

            foreach (var item in items)
            {
                var row = SettingControlFactory.CreateSettingRow(
                    _vm,
                    item,
                    includeDescription: false,
                    controlWidth: 224,
                    clickableLabelInspect: true);
                stack.Children.Add(row);
                _rowMap[item.Key] = (row, expander);
            }

            if (expander is not null)
            {
                CategoriesPanel.Children.Add(expander);
            }
            else
            {
                var card = new Border
                {
                    Style = Application.Current.Resources["DittoCardStyle"] as Style,
                    Padding = new Thickness(18, 14, 18, 14),
                    Child = stack
                };
                CategoriesPanel.Children.Add(card);
            }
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
    private void Undo_Click(object sender, RoutedEventArgs e) => _vm.UndoPreset();
    private void TrimToFit_Click(object sender, RoutedEventArgs e) => _vm.ApplyTrimToFit();
}
