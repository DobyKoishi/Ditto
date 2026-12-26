using System.ComponentModel;
using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Ditto.App.Pages;

public sealed partial class ModsPage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;
    private bool _loading;

    public ModsPage()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged += OnLocChanged;
            RefreshView();
            UiMotionHelper.StaggerEntrance(ModsOptionsCard, ModsEmptyCard, ModsListPanel);
        };
        Unloaded += (_, _) => _vm.Loc.PropertyChanged -= OnLocChanged;
    }

    public void FocusSettingTarget(string targetKey)
    {
        if (targetKey == "reshade_toggle")
        {
            SettingControlFactory.HighlightBorder(ReShadeRow);
        }
        else if (targetKey == "disable_native_mods")
        {
            SettingControlFactory.HighlightBorder(ModsOptionsCard);
        }
    }

    private void OnLocChanged(object? sender, PropertyChangedEventArgs e) => RefreshView();

    private void RefreshView()
    {
        _loading = true;
        try
        {
            var onText = _vm.Loc.Get("ToggleOn");
            var offText = _vm.Loc.Get("ToggleOff");
            DisableNativeToggle.OnContent = EnableReShadeToggle.OnContent = onText;
            DisableNativeToggle.OffContent = EnableReShadeToggle.OffContent = offText;

            DisableNativeToggle.IsOn = _vm.Config.Launch.DisableNativeMods;
            EnableReShadeToggle.Header = _vm.Loc.Get("ModsEnableReShade");
            EnableReShadeToggle.IsOn = _vm.Config.Launch.EnableReShade;
            ModProfileCombo.ItemsSource = _vm.ModProfileNames.ToList();
            ModProfileCombo.SelectedItem = _vm.ActiveModProfile;

            var hasErr = !string.IsNullOrEmpty(_vm.ModsError);
            ModsErrorBar.IsOpen = hasErr;
            ModsErrorBar.Message = _vm.ModsError;

            ModsListPanel.Children.Clear();
            ModsEmptyCard.Visibility = (!hasErr && _vm.Mods.Count == 0) ? Visibility.Visible : Visibility.Collapsed;

            foreach (var mod in _vm.Mods)
            {
                var card = new Border
                {
                    Style = Application.Current.Resources["DittoCardStyle"] as Style,
                    Padding = new Thickness(16, 12, 16, 12)
                };
                var grid = new Grid { ColumnSpacing = 12 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock { Text = mod.FileName, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                info.Children.Add(new TextBlock
                {
                    Text = $"{mod.Kind} | {mod.SizeBytes / 1024.0:0.0} KB | {mod.SourceFolder}",
                    FontSize = 11,
                    Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
                });
                Grid.SetColumn(info, 0);

                var toggle = new ToggleSwitch { IsOn = mod.Enabled, OnContent = onText, OffContent = offText };
                toggle.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, mod.FileName);
                toggle.Toggled += (_, _) =>
                {
                    if (_loading) return;
                    _vm.ToggleMod(mod, toggle.IsOn);
                    RefreshView();
                };
                Grid.SetColumn(toggle, 1);

                grid.Children.Add(info);
                grid.Children.Add(toggle);
                card.Child = grid;
                ModsListPanel.Children.Add(card);
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private void DisableNativeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.Config.Launch.DisableNativeMods = DisableNativeToggle.IsOn;
        _vm.SaveConfig();
    }

    private void EnableReShadeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.Config.Launch.EnableReShade = EnableReShadeToggle.IsOn;
        _vm.SaveConfig();
    }

    private void ModProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ModProfileCombo.SelectedItem is not string name) return;
        _vm.ActiveModProfile = name;
        RefreshView();
    }

    private void CreateProfile_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NewModProfileBox.Text)) return;
        _vm.CreateModProfile(NewModProfileBox.Text);
        NewModProfileBox.Text = string.Empty;
        RefreshView();
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        _vm.DeleteModProfile(_vm.ActiveModProfile);
        RefreshView();
    }

    private void OpenModsFolder_Click(object sender, RoutedEventArgs e) =>
        MainViewModel.OpenDirectoryInExplorer(_vm.ActiveModsPath);

    private void RefreshMods_Click(object sender, RoutedEventArgs e)
    {
        _vm.RefreshMods();
        RefreshView();
    }
}
