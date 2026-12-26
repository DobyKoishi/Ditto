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
            UpdatePresetButtons(animate: false);
            UiMotionHelper.StaggerEntrance(PresetStripCard, CategoriesPanel, InspectorCard, InspectorVramCard);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => UpdatePresetIndicator(animate: false));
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
        UpdatePresetButtons(animate: false);
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActivePresetId))
        {
            UpdatePresetButtons(animate: true);
        }
        else if (e.PropertyName == nameof(MainViewModel.InspectedSetting))
        {
            UiMotionHelper.FadeSlideIn(InspectorBodyStack, fromY: 4, durationMs: 140);
        }
    }

    private void PresetButtonsGrid_SizeChanged(object sender, SizeChangedEventArgs e) => UpdatePresetIndicator(animate: false);

    private void UpdatePresetButtons(bool animate = false)
    {
        AutoConfigBtn.Content = _vm.Loc.Get("AutoConfigShortButton");
        BtnCustom.Content = _vm.Loc.Get("PresetCustomLabel");

        var slotActive = SettingControlFactory.GetStyle("DittoPresetSlotActiveButtonStyle");
        var slotNormal = SettingControlFactory.GetStyle("DittoPresetSlotButtonStyle");
        foreach (var (btn, id) in new[]
        {
            (BtnSeriesS, PresetCatalog.SeriesSId),
            (BtnSeriesX, PresetCatalog.SeriesXId),
            (BtnSeriesXAdv, PresetCatalog.SeriesXAdvancedId),
            (BtnPs5Pro, PresetCatalog.Ps5ProId),
            (BtnCustom, PresetCatalog.CustomId)
        })
        {
            var isActive = string.Equals(_vm.ActivePresetId, id, StringComparison.OrdinalIgnoreCase);
            if (isActive && slotActive is not null) btn.Style = slotActive;
            else if (!isActive && slotNormal is not null) btn.Style = slotNormal;
        }
        UpdatePresetIndicator(animate);
    }

    private void UpdatePresetIndicator(bool animate)
    {
        Button? activeBtn = _vm.ActivePresetId?.ToLowerInvariant() switch
        {
            PresetCatalog.SeriesSId => BtnSeriesS,
            PresetCatalog.SeriesXId => BtnSeriesX,
            PresetCatalog.SeriesXAdvancedId => BtnSeriesXAdv,
            PresetCatalog.Ps5ProId => BtnPs5Pro,
            PresetCatalog.CustomId => BtnCustom,
            _ => null
        };
        if (activeBtn is null)
        {
            PresetActiveIndicator.Visibility = Visibility.Collapsed;
            return;
        }
        UiMotionHelper.ApplySlidingIndicator(PresetActiveIndicator, activeBtn, PresetButtonsGrid, animate, durationMs: 220);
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
