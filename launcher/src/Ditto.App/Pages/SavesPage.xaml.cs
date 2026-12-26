using System.ComponentModel;
using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Ditto.App.Pages;

public sealed partial class SavesPage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;

    public SavesPage()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged += OnLocChanged;
            RefreshView();
            UiMotionHelper.StaggerEntrance(ProfilesCard, SavesActiveCard, BackupsCard, DiscoveredCard);
        };
        Unloaded += (_, _) => _vm.Loc.PropertyChanged -= OnLocChanged;
    }

    public void FocusSettingTarget(string targetKey)
    {
        if (targetKey == "settings_profiles")
        {
            SettingControlFactory.HighlightBorder(ProfilesCard);
        }
        else if (targetKey == "saves_active")
        {
            SettingControlFactory.HighlightBorder(SavesActiveCard);
        }
    }

    private void OnLocChanged(object? sender, PropertyChangedEventArgs e) => RefreshView();

    private void RefreshView()
    {
        ProfilesListPanel.Children.Clear();
        ProfilesEmptyText.Visibility = _vm.SavedProfileNames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var name in _vm.SavedProfileNames)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.Medium });
            var applyBtn = new Button { Content = _vm.Loc.Get("ApplyButton"), Style = SettingControlFactory.GetStyle("DittoSecondaryButtonStyle"), Padding = new Thickness(12, 4, 12, 4) };
            applyBtn.Click += (_, _) => _vm.LoadSavedProfile(name);
            Grid.SetColumn(applyBtn, 1);

            var delBtn = new Button
            {
                Content = _vm.Loc.DeleteButton,
                Style = SettingControlFactory.GetStyle("DittoDangerButtonStyle"),
                Padding = new Thickness(12, 4, 12, 4)
            };
            delBtn.Click += (_, _) =>
            {
                _vm.DeleteSavedProfile(name);
                RefreshView();
            };
            Grid.SetColumn(delBtn, 2);

            row.Children.Add(applyBtn);
            row.Children.Add(delBtn);
            ProfilesListPanel.Children.Add(row);
        }

        var link = _vm.ActiveSavesLinkTarget;
        if (!string.IsNullOrWhiteSpace(link))
        {
            LinkTargetText.Text = $"{_vm.Loc.SavesLinkBadge}: {link}";
            LinkTargetText.Visibility = Visibility.Visible;
        }
        else
        {
            LinkTargetText.Visibility = Visibility.Collapsed;
        }

        var hasErr = !string.IsNullOrEmpty(_vm.SavesError);
        SavesErrorBar.IsOpen = hasErr;
        SavesErrorBar.Message = _vm.SavesError;
        SavesEmptyText.Visibility = (!hasErr && _vm.SaveFiles.Count == 0) ? Visibility.Visible : Visibility.Collapsed;
        var totalKb = _vm.SaveFiles.Sum(f => f.SizeBytes) / 1024.0;
        SavesSummaryText.Text = _vm.Loc.IsChinese
            ? $"共 {_vm.SaveFiles.Count} 个文件，合计 {totalKb:0.0} KB"
            : $"{_vm.SaveFiles.Count} files, {totalKb:0.0} KB total";

        BackupsListPanel.Children.Clear();
        BackupsEmptyText.Visibility = _vm.SaveBackups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var backup in _vm.SaveBackups)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 1 };
            info.Children.Add(new TextBlock { Text = backup.Name, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.Medium });
            info.Children.Add(new TextBlock
            {
                Text = $"{backup.FileCount} files | {backup.TotalBytes / 1024.0:0.0} KB | {backup.CreatedAt:yyyy-MM-dd HH:mm}",
                FontSize = 11,
                Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
            });
            row.Children.Add(info);

            var restoreBtn = new Button { Content = _vm.Loc.RestoreButton, Style = SettingControlFactory.GetStyle("DittoSecondaryButtonStyle") };
            restoreBtn.Click += async (_, _) =>
            {
                var dlg = new ContentDialog
                {
                    Title = backup.Name,
                    Content = _vm.Loc.Get("SavesRestoreConfirm"),
                    PrimaryButtonText = _vm.Loc.RestoreButton,
                    CloseButtonText = _vm.Loc.Get("CancelButton"),
                    XamlRoot = XamlRoot
                };
                if (await dlg.ShowAsync() == ContentDialogResult.Primary)
                {
                    _vm.RestoreSaveBackup(backup);
                    RefreshView();
                }
            };
            Grid.SetColumn(restoreBtn, 1);
            row.Children.Add(restoreBtn);
            BackupsListPanel.Children.Add(row);
        }

        DiscoveredPanel.Children.Clear();
        foreach (var disc in _vm.DiscoveredSaves)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 1 };
            info.Children.Add(new TextBlock { Text = $"{disc.Label} ({disc.FileCount} files)", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.Medium });
            info.Children.Add(new TextBlock
            {
                Text = disc.SavesPath,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
            });
            row.Children.Add(info);

            var useBtn = new Button { Content = _vm.Loc.Get("UseFolderButton"), Style = SettingControlFactory.GetStyle("DittoSecondaryButtonStyle") };
            useBtn.Click += (_, _) =>
            {
                _vm.SwitchToSaveDataRoot(disc);
                RefreshView();
            };
            Grid.SetColumn(useBtn, 1);
            row.Children.Add(useBtn);
            DiscoveredPanel.Children.Add(row);
        }
    }

    private void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ProfileNameBox.Text)) return;
        _vm.SaveCurrentAsProfile(ProfileNameBox.Text);
        ProfileNameBox.Text = string.Empty;
        RefreshView();
    }

    private async void ExportProfile_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker { SuggestedFileName = "ditto-profile" };
        picker.FileTypeChoices.Add("JSON", [".json"]);
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, App.MainWindowInstance.WindowHandle);
        }
        var file = await picker.PickSaveFileAsync();
        if (file is not null) _vm.ExportActiveProfile(file.Path);
    }

    private async void ImportProfile_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".json");
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, App.MainWindowInstance.WindowHandle);
        }
        var file = await picker.PickSingleFileAsync();
        if (file is not null)
        {
            _vm.ImportProfileFromJson(file.Path);
            RefreshView();
        }
    }

    private void BackupSaves_Click(object sender, RoutedEventArgs e)
    {
        _vm.BackupSaves();
        RefreshView();
    }

    private void OpenSaves_Click(object sender, RoutedEventArgs e) => MainViewModel.OpenDirectoryInExplorer(_vm.ActiveSavesPath);
    private void RefreshSaves_Click(object sender, RoutedEventArgs e)
    {
        _vm.RefreshSaves();
        RefreshView();
    }
}
