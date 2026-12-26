using System.ComponentModel;
using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Ditto.Core.Models;
using Ditto.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ditto.App.Pages;

public sealed partial class SystemPage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;
    private bool _loading;

    public SystemPage()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) =>
        {
            _vm.PropertyChanged += OnVmChanged;
            _vm.Loc.PropertyChanged += OnLocChanged;
            _vm.RefreshRuntimeLibraries();
            RefreshAll();
            UiMotionHelper.StaggerEntrance(RuntimeLibsCard, UpdateCard, HealthChecksCard, CompileCard, AdvancedCard, LogsCard);
        };
        Unloaded += (_, _) =>
        {
            _vm.PropertyChanged -= OnVmChanged;
            _vm.Loc.PropertyChanged -= OnLocChanged;
        };
    }

    public void FocusSettingTarget(string targetKey)
    {
        var card = targetKey switch
        {
            "runtime_libs" => RuntimeLibsCard,
            "app_updates" => UpdateCard,
            "health_checks" => HealthChecksCard,
            "compile_section" => CompileCard,
            "advanced_section" => AdvancedCard,
            "logs_section" => LogsCard,
            _ => null
        };
        if (card is not null)
        {
            SettingControlFactory.HighlightBorder(card);
        }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.CompileLogText):
                CompileOutputBox.Text = _vm.CompileLogText;
                break;
            case nameof(MainViewModel.SelectedLogContent):
                LogContentBox.Text = _vm.SelectedLogContent;
                break;
            case nameof(MainViewModel.SystemSnapshot):
                RenderHealthChecks();
                break;
            case nameof(MainViewModel.IsBusySystem):
                HealthBusyRing.Visibility = _vm.IsBusySystem ? Visibility.Visible : Visibility.Collapsed;
                break;
            case nameof(MainViewModel.RuntimeLibraries):
            case nameof(MainViewModel.ActiveDownloadLibraryId):
            case nameof(MainViewModel.DownloadProgressPercent):
            case nameof(MainViewModel.DownloadProgressText):
            case nameof(MainViewModel.IsDownloadingRuntime):
                RenderRuntimeLibraries();
                break;
            case nameof(MainViewModel.UpdateResult):
            case nameof(MainViewModel.IsCheckingUpdates):
            case nameof(MainViewModel.IsDownloadingUpdate):
            case nameof(MainViewModel.UpdateDownloadPercent):
            case nameof(MainViewModel.UpdateStageText):
                RenderUpdateSection();
                break;
            case nameof(MainViewModel.IsCompiling):
                UpdateCompileButton();
                break;
            case nameof(MainViewModel.IsBuildingPack):
            case nameof(MainViewModel.PackBuildPercent):
            case nameof(MainViewModel.PackBuildStatusText):
            case nameof(MainViewModel.HasRenderPack):
                UpdatePackSection();
                break;
        }
    }

    private void OnLocChanged(object? sender, PropertyChangedEventArgs e) => RefreshAll();

    private void RefreshAll()
    {
        _loading = true;
        try
        {
            var isZh = _vm.Loc.IsChinese;
            var onText = _vm.Loc.Get("ToggleOn");
            var offText = _vm.Loc.Get("ToggleOff");
            LazyPipelinesToggle.OnContent = GpuDiagToggle.OnContent = onText;
            LazyPipelinesToggle.OffContent = GpuDiagToggle.OffContent = offText;

            HealthBusyRing.Visibility = _vm.IsBusySystem ? Visibility.Visible : Visibility.Collapsed;

            CompileThreadsSlider.Maximum = Math.Max(4, Environment.ProcessorCount);
            CompileThreadsSlider.Value = Math.Clamp(_vm.Config.Launch.CompileThreads, 1, (int)CompileThreadsSlider.Maximum);
            CompileThreadsReadout.Text = $"{(int)CompileThreadsSlider.Value}";

            var prepOptions = new[] { "full", "balanced", "fast" }
                .Select(raw => new SettingChoiceOption(raw, SettingValueFormatter.FormatPrepareMode(raw, isZh)))
                .ToList();
            PrepareModeCombo.ItemsSource = prepOptions;
            PrepareModeCombo.SelectedItem = prepOptions.FirstOrDefault(o => string.Equals(o.RawValue, _vm.Config.Launch.PrepareMode, StringComparison.OrdinalIgnoreCase)) ?? prepOptions[0];

            UpdateCompileButton();
            UpdatePackSection();

            DStorageSlider.Value = Math.Clamp(_vm.Config.Launch.DStorageCacheGb, 0, 100);
            DStorageReadout.Text = $"{(int)DStorageSlider.Value} GB";
            StreamBudgetBox.Text = _vm.Config.Launch.StreamBudgetMb?.ToString() ?? string.Empty;
            WorkersBox.Text = _vm.Config.Launch.SubrenderWorkers?.ToString() ?? string.Empty;
            LazyPipelinesToggle.IsOn = _vm.Config.Launch.LazyPipelines;
            GpuDiagToggle.IsOn = _vm.Config.Launch.GpuCrashDiagnostics;

            RenderRuntimeLibraries();
            RenderUpdateSection();
            RenderHealthChecks();
            RenderEnvVars();

            LogsEmptyText.Visibility = _vm.LogFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LogFileCombo.ItemsSource = _vm.LogFiles.ToList();
            if (!string.IsNullOrEmpty(_vm.SelectedLogPath) && _vm.LogFiles.Contains(_vm.SelectedLogPath))
            {
                LogFileCombo.SelectedItem = _vm.SelectedLogPath;
            }
            CompileOutputBox.Text = _vm.CompileLogText;
            LogContentBox.Text = _vm.SelectedLogContent;
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateCompileButton()
    {
        CompileActionBtn.Content = _vm.IsCompiling
            ? _vm.Loc.Get("LaunchCompiling")
            : _vm.Loc.Get("CompileButton");
    }

    private void UpdatePackSection()
    {
        var coreDir = RuntimeLibraryService.ResolveRuntimeBinDirectory(_vm.Config.Paths.RuntimeExe);
        var packPath = string.IsNullOrWhiteSpace(coreDir) ? string.Empty : Path.Combine(coreDir, "render.pack");
        var hasPack = !string.IsNullOrWhiteSpace(packPath) && File.Exists(packPath);
        var hasPacker = _vm.CanBuildRenderPack;

        if (_vm.IsBuildingPack)
        {
            PackProgressBar.Visibility = Visibility.Visible;
            PackProgressBar.IsIndeterminate = _vm.PackBuildPercent <= 0;
            PackProgressBar.Value = _vm.PackBuildPercent;
            PackStatusText.Text = string.IsNullOrWhiteSpace(_vm.PackBuildStatusText)
                ? _vm.Loc.Get("SystemPackBuilding")
                : _vm.PackBuildStatusText;
            PackActionBtn.Content = _vm.Loc.Get("CancelButton");
            PackActionBtn.IsEnabled = true;
            return;
        }

        PackProgressBar.Visibility = Visibility.Collapsed;
        if (hasPack)
        {
            var mb = new FileInfo(packPath).Length / (1024.0 * 1024.0);
            var statusKey = RuntimeLaunchBuilder.IsLegacyRenderPack(packPath)
                ? "SystemPackStatusLegacy"
                : "SystemPackStatusBuilt";
            PackStatusText.Text = $"{_vm.Loc.Get(statusKey)} ({mb:0.0} MB)";
            PackActionBtn.Content = _vm.Loc.Get("SystemPackRebuildButton");
        }
        else
        {
            PackStatusText.Text = _vm.Loc.Get("SystemPackStatusMissing");
            PackActionBtn.Content = _vm.Loc.Get("SystemPackBuildButton");
        }
        PackActionBtn.IsEnabled = hasPacker;
    }

    private void RenderRuntimeLibraries()
    {
        var isZh = _vm.Loc.IsChinese;
        RuntimeLibsPanel.Children.Clear();

        foreach (var status in _vm.RuntimeLibraries)
        {
            var spec = status.Spec;
            var isThisDownloading = string.Equals(_vm.ActiveDownloadLibraryId, spec.Id, StringComparison.OrdinalIgnoreCase);

            var rowBorder = new Border
            {
                Style = SettingControlFactory.GetStyle("DittoSubCardStyle")
            };

            var rootStack = new StackPanel { Spacing = 8 };
            var topGrid = new Grid { ColumnSpacing = 12 };
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 3 };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleRow.Children.Add(new TextBlock
            {
                Text = isZh ? spec.NameZh : spec.NameEn,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Style = SettingControlFactory.GetStyle("DittoPrimaryTextStyle")
            });

            if (!status.IsInstalled)
            {
                var badge = new Border
                {
                    Style = SettingControlFactory.GetStyle("DittoStatusBadgeStyle"),
                    Child = new TextBlock
                    {
                        Text = _vm.Loc.Get("RtMissing"),
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Style = SettingControlFactory.GetStyle("DittoWarnTextStyle")
                    }
                };
                titleRow.Children.Add(badge);
            }
            info.Children.Add(titleRow);

            info.Children.Add(new TextBlock
            {
                Text = isZh ? spec.DescZh : spec.DescEn,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
            });

            var detailParts = new List<string> { spec.SourceLabel };
            if (status.PresentFiles.Length > 0)
            {
                detailParts.Add(isZh
                    ? $"已检测：{string.Join(", ", status.PresentFiles)}"
                    : $"Found: {string.Join(", ", status.PresentFiles)}");
            }
            if (status.MissingFiles.Length > 0)
            {
                detailParts.Add(isZh
                    ? $"缺失：{string.Join(", ", status.MissingFiles)}"
                    : $"Missing: {string.Join(", ", status.MissingFiles)}");
            }
            info.Children.Add(new TextBlock
            {
                Text = string.Join(" | ", detailParts),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
            });

            Grid.SetColumn(info, 0);
            topGrid.Children.Add(info);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrWhiteSpace(status.TargetDirectory))
            {
                var folderBtn = new Button
                {
                    Content = _vm.Loc.Get("OpenFolderButton"),
                    Style = SettingControlFactory.GetStyle("DittoSubtleButtonStyle"),
                    FontSize = 12,
                    Padding = new Thickness(10, 5, 10, 5)
                };
                folderBtn.Click += (_, _) => MainViewModel.OpenDirectoryInExplorer(status.TargetDirectory);
                actions.Children.Add(folderBtn);
            }

            if (isThisDownloading)
            {
                var cancelBtn = new Button
                {
                    Content = _vm.Loc.Get("CancelButton"),
                    FontSize = 12,
                    Padding = new Thickness(12, 5, 12, 5)
                };
                cancelBtn.Click += (_, _) => _vm.CancelRuntimeDownload();
                actions.Children.Add(cancelBtn);
            }
            else if (spec.SupportsDirectDownload)
            {
                var dlBtn = new Button
                {
                    Content = status.IsInstalled ? _vm.Loc.Get("RtReinstallButton") : _vm.Loc.Get("RtDownloadButton"),
                    Style = SettingControlFactory.GetStyle(status.IsInstalled ? "DittoSecondaryButtonStyle" : "DittoAccentButtonStyle"),
                    FontSize = 12,
                    Padding = new Thickness(12, 5, 12, 5),
                    IsEnabled = !_vm.IsDownloadingRuntime
                };
                dlBtn.Click += async (_, _) => await _vm.DownloadRuntimeLibraryAsync(spec.Id);
                actions.Children.Add(dlBtn);
            }
            else
            {
                var siteBtn = new Button
                {
                    Content = _vm.Loc.Get("RtOfficialSiteButton"),
                    Style = SettingControlFactory.GetStyle("DittoSecondaryButtonStyle"),
                    FontSize = 12,
                    Padding = new Thickness(12, 5, 12, 5)
                };
                siteBtn.Click += (_, _) => MainViewModel.OpenUri(spec.OfficialUrl);
                actions.Children.Add(siteBtn);
            }

            Grid.SetColumn(actions, 1);
            topGrid.Children.Add(actions);
            rootStack.Children.Add(topGrid);

            if (isThisDownloading)
            {
                rootStack.Children.Add(new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = _vm.DownloadProgressPercent,
                    Height = 6,
                    CornerRadius = new CornerRadius(3)
                });
                rootStack.Children.Add(new TextBlock
                {
                    Text = $"{_vm.DownloadProgressText} ({_vm.DownloadProgressPercent:0}%)",
                    FontSize = 11,
                    Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
                });
            }

            rowBorder.Child = rootStack;
            RuntimeLibsPanel.Children.Add(rowBorder);
        }
    }

    private void RenderUpdateSection()
    {
        CheckUpdatesBtn.IsEnabled = !_vm.IsCheckingUpdates && !_vm.IsDownloadingUpdate;
        OpenReleaseBtn.Content = _vm.Loc.Get("UpdateOpenRelease");
        DownloadUpdateBtn.Content = _vm.Loc.Get("UpdateInstallButton");

        var res = _vm.UpdateResult;
        OpenReleaseBtn.Visibility = res?.ReleaseUrl is { Length: > 0 } && res.Status != UpdateCheckStatus.Error
            ? Visibility.Visible
            : Visibility.Collapsed;
        DownloadUpdateBtn.Visibility = res?.Status == UpdateCheckStatus.UpdateAvailable && res.AssetDownloadUrl is { Length: > 0 }
            ? Visibility.Visible
            : Visibility.Collapsed;
        DownloadUpdateBtn.IsEnabled = !_vm.IsDownloadingUpdate;

        UpdateProgressPanel.Visibility = _vm.IsDownloadingUpdate ? Visibility.Visible : Visibility.Collapsed;
        UpdateStageText.Text = _vm.UpdateStageText;
        UpdateProgressBar.Value = _vm.UpdateDownloadPercent;
    }

    private void RenderHealthChecks()
    {
        HealthChecksPanel.Children.Clear();
        if (_vm.SystemSnapshot is not { } s) return;

        CacheStatsText.Text = _vm.Loc.IsChinese
            ? $"管线：{s.PipelineCacheFiles} 个文件 ({s.PipelineCacheMb:0.0} MB) | 着色器：{s.ShaderCacheFiles} 个文件 ({s.ShaderCacheMb:0.0} MB) | DirectStorage：{s.DStorageCacheGb:0.00} GB"
            : $"Pipelines: {s.PipelineCacheFiles} files ({s.PipelineCacheMb:0.0} MB) | Shaders: {s.ShaderCacheFiles} files ({s.ShaderCacheMb:0.0} MB) | DirectStorage: {s.DStorageCacheGb:0.00} GB";

        foreach (var check in s.Checks)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var glyph = check.Status switch { "ok" => "\uE73E", "warn" => "\uE7BA", _ => "\uE711" };
            var iconStyleKey = check.Status switch { "ok" => "DittoOkIconStyle", "warn" => "DittoWarnIconStyle", _ => "DittoErrIconStyle" };
            var icon = new FontIcon
            {
                Glyph = glyph,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                Style = SettingControlFactory.GetStyle(iconStyleKey)
            };
            Grid.SetColumn(icon, 0);

            var text = new StackPanel { Spacing = 1 };
            text.Children.Add(new TextBlock
            {
                Text = _vm.Loc.Get(check.TitleKey),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Style = SettingControlFactory.GetStyle("DittoPrimaryTextStyle")
            });
            text.Children.Add(new TextBlock
            {
                Text = check.Detail,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
            });
            Grid.SetColumn(text, 1);

            row.Children.Add(icon);
            row.Children.Add(text);

            if (check.ActionType == "uri" && !string.IsNullOrEmpty(check.ActionTarget))
            {
                var btn = new Button { Content = _vm.Loc.NavSettings, FontSize = 11, Padding = new Thickness(10, 4, 10, 4) };
                btn.Click += (_, _) => MainViewModel.OpenUri(check.ActionTarget);
                Grid.SetColumn(btn, 2);
                row.Children.Add(btn);
            }
            else if (check.ActionType == "settings")
            {
                var btn = new Button { Content = _vm.Loc.NavSettings, FontSize = 11, Padding = new Thickness(10, 4, 10, 4) };
                btn.Click += (_, _) => App.MainWindowInstance?.NavigateTo("settings");
                Grid.SetColumn(btn, 2);
                row.Children.Add(btn);
            }
            else if (check.ActionType == "runtimes")
            {
                var btn = new Button { Content = _vm.Loc.Get("RtGoManage"), FontSize = 11, Padding = new Thickness(10, 4, 10, 4) };
                btn.Click += (_, _) => SettingControlFactory.HighlightBorder(RuntimeLibsCard);
                Grid.SetColumn(btn, 2);
                row.Children.Add(btn);
            }

            HealthChecksPanel.Children.Add(row);
        }
    }

    private void RenderEnvVars()
    {
        EnvVarsPanel.Children.Clear();
        foreach (var row in _vm.EnvVars)
        {
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = $"{row.Key} = {row.Value}", FontFamily = new FontFamily("Consolas"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            var del = new Button
            {
                Content = _vm.Loc.DeleteButton,
                Style = SettingControlFactory.GetStyle("DittoDangerButtonStyle"),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11
            };
            del.Click += (_, _) =>
            {
                _vm.RemoveEnvVar(row.Key);
                RenderEnvVars();
            };
            Grid.SetColumn(del, 1);
            g.Children.Add(del);
            EnvVarsPanel.Children.Add(g);
        }
    }

    private void RefreshRuntimeLibs_Click(object sender, RoutedEventArgs e) => _vm.RefreshRuntimeLibraries();
    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await _vm.CheckForUpdatesAsync(showToast: true, showPopupIfAvailable: true);
    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.UpdateResult?.ReleaseUrl is { Length: > 0 } url) MainViewModel.OpenUri(url);
    }
    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e) => await _vm.InstallUpdateAsync();
    private async void RefreshHealth_Click(object sender, RoutedEventArgs e) => await _vm.RefreshSystemAsync();

    private async void PreviewCommand_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox
        {
            Text = _vm.BuildCommandPreviewText(),
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            MinWidth = 520,
            MaxHeight = 360
        };
        var dlg = new ContentDialog
        {
            Title = _vm.Loc.SystemCommandTitle,
            Content = box,
            CloseButtonText = _vm.Loc.Get("CloseButton"),
            XamlRoot = XamlRoot
        };
        await dlg.ShowAsync();
    }

    private async void CompileAction_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsCompiling) _vm.CancelCompile();
        else await _vm.StartCompileAsync();
    }

    private async void PackAction_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsBuildingPack) _vm.CancelPackBuild();
        else await _vm.EnsureRenderPackBuiltAsync(forceRebuild: _vm.HasRenderPack);
    }

    private void CompileThreadsSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (CompileThreadsReadout is null) return;
        var val = Math.Clamp((int)Math.Round(e.NewValue), 1, Math.Max(1, Environment.ProcessorCount));
        CompileThreadsReadout.Text = $"{val}";
        if (_loading) return;
        _vm.Config.Launch.CompileThreads = val;
        _vm.SaveConfig();
    }

    private void PrepareModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || PrepareModeCombo.SelectedItem is not SettingChoiceOption opt) return;
        _vm.Config.Launch.PrepareMode = opt.RawValue;
        _vm.SaveConfig();
    }

    private void DStorageSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (DStorageReadout is null) return;
        var val = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        DStorageReadout.Text = $"{val} GB";
        if (_loading) return;
        _vm.Config.Launch.DStorageCacheGb = val;
        _vm.SaveConfig();
    }

    private void AdvancedTextLostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.Config.Launch.StreamBudgetMb = int.TryParse(StreamBudgetBox.Text.Trim(), out var sb) && sb > 0 ? sb : null;
        _vm.Config.Launch.SubrenderWorkers = int.TryParse(WorkersBox.Text.Trim(), out var sw) && sw > 0 ? sw : null;
        _vm.SaveConfig();
    }

    private void AdvancedToggle(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.Config.Launch.LazyPipelines = LazyPipelinesToggle.IsOn;
        _vm.Config.Launch.GpuCrashDiagnostics = GpuDiagToggle.IsOn;
        _vm.SaveConfig();
    }

    private void AddEnvVar_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(EnvKeyBox.Text)) return;
        _vm.AddEnvVar(EnvKeyBox.Text, EnvValBox.Text);
        EnvKeyBox.Text = string.Empty;
        EnvValBox.Text = string.Empty;
        RenderEnvVars();
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) =>
        MainViewModel.OpenDirectoryInExplorer(RuntimeLaunchBuilder.GetLogDirectory(_vm.Config));

    private void RefreshLogs_Click(object sender, RoutedEventArgs e)
    {
        _vm.RefreshLogs();
        LogsEmptyText.Visibility = _vm.LogFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LogFileCombo.ItemsSource = _vm.LogFiles.ToList();
    }

    private void LogFileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LogFileCombo.SelectedItem is not string path) return;
        _vm.OpenLogFile(path);
    }
}
