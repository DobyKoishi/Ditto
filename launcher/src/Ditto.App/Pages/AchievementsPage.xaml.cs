using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Ditto.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ditto.App.Pages;

public sealed partial class AchievementsPage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;
    private AchievementSnapshot? _snapshot;
    private string _filter = "all";
    private bool _showSecrets;

    public AchievementsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged += OnLocChanged;
            ApplyLabels();
            Reload();
            UiMotionHelper.StaggerEntrance(SummaryCard, RowsPanel);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => UpdateFilterIndicator(animate: false));
        };
        Unloaded += (_, _) => _vm.Loc.PropertyChanged -= OnLocChanged;
    }

    public void FocusSettingTarget(string targetKey) { }

    private void OnLocChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ApplyLabels();
        RenderRows();
    }

    private void ApplyLabels()
    {
        var isZh = _vm.Loc.IsChinese;
        PageTitleText.Text = isZh ? "成就" : "Achievements";
        SyncBtn.Content = isZh ? "从存档与运行库同步" : "Sync from saves & siblings";
        ResetBtn.Content = isZh ? "备份并重置" : "Backup & reset";
        UnlockedLabel.Text = isZh ? "已解锁" : "Unlocked";
        ScoreLabel.Text = isZh ? "玩家分数" : "Gamerscore";
        var totalCount = _snapshot?.Rows.Count ?? 55;
        FilterAllBtn.Content = isZh ? $"全部 ({totalCount})" : $"All ({totalCount})";
        FilterUnlockedBtn.Content = isZh ? "已解锁" : "Unlocked";
        FilterLockedBtn.Content = isZh ? "未解锁" : "Locked";
        SearchBox.PlaceholderText = isZh ? "筛选成就..." : "Filter achievements...";
        ShowSecretsLabel.Text = isZh ? "显示隐藏成就" : "Show secrets";
        UpdateFilterButtons();
    }

    private void Reload()
    {
        _snapshot = AchievementService.BuildSnapshot(_vm.Config.Paths.DataDir, _vm.ActiveSavesPath);
        UpdateSummary();
        UpdateFilterButtons();
        RenderRows();
    }

    private void UpdateSummary()
    {
        if (_snapshot is null) return;
        var isZh = _vm.Loc.IsChinese;
        var unlockedTotal = _snapshot.Rows.Count(r => r.IsUnlocked);
        var allTotal = _snapshot.Rows.Count;
        UnlockedValue.Text = $"{unlockedTotal} / {allTotal}";
        FilterAllBtn.Content = isZh ? $"全部 ({allTotal})" : $"All ({allTotal})";
        ScoreValue.Text = $"{_snapshot.GamerscoreEarned} / {_snapshot.GamerscoreTotal} G";
        var pct = Math.Clamp((int)Math.Round(unlockedTotal * 100.0 / Math.Max(1, allTotal)), 0, 100);
        CompletionPercentText.Text = $"{pct}%";

        if (_snapshot.SaveInfo.SlotCount > 0)
        {
            var latest = _snapshot.SaveInfo.LatestSlotName ?? "Save";
            SaveSyncStatusText.Text = isZh
                ? $"已检测 {_snapshot.SaveInfo.SlotCount} 个存档槽位（最新：{latest}），启动游戏后会自动静默同步任务进度。"
                : $"{_snapshot.SaveInfo.SlotCount} save slots detected (latest: {latest}). Progress auto-syncs silently in game.";
        }
        else
        {
            SaveSyncStatusText.Text = isZh
                ? "未检测到本地存档槽位；游玩时会自动记录解锁。"
                : "No local save slots detected; unlocks are tracked automatically in game.";
        }

        UpdateProgressBar();
    }

    private void ProgressTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateProgressBar();

    private void UpdateProgressBar()
    {
        if (_snapshot is null || ProgressTrack.ActualWidth <= 0) return;
        var ratio = Math.Clamp(_snapshot.Rows.Count(r => r.IsUnlocked) / (double)Math.Max(1, _snapshot.Rows.Count), 0.0, 1.0);
        UiMotionHelper.AnimateWidth(ProgressFill, ProgressTrack.ActualWidth * ratio, 300);
    }

    private void FilterBarGrid_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateFilterIndicator(animate: false);

    private void UpdateFilterButtons(bool animate = false)
    {
        var active = SettingControlFactory.GetStyle("DittoPresetSlotActiveButtonStyle");
        var inactive = SettingControlFactory.GetStyle("DittoSegmentedButtonStyle");
        if (active is null || inactive is null) return;
        FilterAllBtn.Style = _filter == "all" ? active : inactive;
        FilterUnlockedBtn.Style = _filter == "unlocked" ? active : inactive;
        FilterLockedBtn.Style = _filter == "locked" ? active : inactive;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => UpdateFilterIndicator(animate));
    }

    private void UpdateFilterIndicator(bool animate)
    {
        var target = _filter switch
        {
            "unlocked" => FilterUnlockedBtn,
            "locked" => FilterLockedBtn,
            _ => FilterAllBtn
        };
        UiMotionHelper.ApplySlidingIndicator(FilterActiveIndicator, target, FilterBarGrid, animate, durationMs: 190);
    }

    private void RenderRows()
    {
        RowsPanel.Children.Clear();
        if (_snapshot is null) return;
        var isZh = _vm.Loc.IsChinese;
        var q = SearchBox.Text?.Trim() ?? string.Empty;

        foreach (var row in _snapshot.Rows)
        {
            if (_filter == "unlocked" && !row.IsUnlocked) continue;
            if (_filter == "locked" && row.IsUnlocked) continue;

            var masked = row.Meta.Hidden && !row.IsUnlocked && !_showSecrets;
            var title = masked ? (isZh ? "隐藏成就" : "Secret achievement") : row.Meta.GetTitle(isZh);
            var desc = masked ? (isZh ? "继续游玩以解锁此隐藏成就。" : "Keep playing to reveal this secret achievement.") : row.Meta.GetDescription(isZh);

            if (!string.IsNullOrEmpty(q) &&
                !title.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !desc.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !row.Meta.TitleEn.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var tierColor = row.Meta.Tier switch
            {
                AchievementTier.Mythic => Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x78, 0x82),
                AchievementTier.Gold => Windows.UI.Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B),
                AchievementTier.Silver => Windows.UI.Color.FromArgb(0xFF, 0x9C, 0xA3, 0xAF),
                _ => Windows.UI.Color.FromArgb(0xFF, 0xCD, 0x7F, 0x32)
            };

            var grid = new Grid { ColumnSpacing = 14 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = row.IsUnlocked ? "\uE735" : (masked ? "\uE72E" : "\uE734"),
                FontSize = 18,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(row.IsUnlocked ? tierColor : Windows.UI.Color.FromArgb(0x99, 0x88, 0x88, 0x88))
            };
            Grid.SetColumn(icon, 0);

            var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Style = SettingControlFactory.GetStyle("DittoPrimaryTextStyle")
            });
            info.Children.Add(new TextBlock
            {
                Text = desc,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
            });
            if (!row.IsUnlocked && row.Percent > 0)
            {
                info.Children.Add(new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = row.Percent,
                    Height = 4,
                    MaxWidth = 240,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }
            Grid.SetColumn(info, 1);

            var right = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            if (row.Meta.Gamerscore > 0)
            {
                right.Children.Add(new TextBlock
                {
                    Text = $"{row.Meta.Gamerscore} G",
                    FontSize = 13,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Style = SettingControlFactory.GetStyle(row.IsUnlocked ? "DittoPrimaryTextStyle" : "DittoSecondaryTextStyle")
                });
            }
            var statusText = row.IsUnlocked
                ? (row.UnlockedAt is { } ts
                    ? DateTimeOffset.FromUnixTimeSeconds(ts).LocalDateTime.ToString("yyyy-MM-dd")
                    : (isZh ? "已解锁" : "Unlocked"))
                : (row.Percent > 0 ? $"{row.Percent}%" : string.Empty);
            if (!string.IsNullOrEmpty(statusText))
            {
                right.Children.Add(new TextBlock
                {
                    Text = statusText,
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
                });
            }
            Grid.SetColumn(right, 2);

            grid.Children.Add(icon);
            grid.Children.Add(info);
            grid.Children.Add(right);

            var card = new Border
            {
                Style = SettingControlFactory.GetStyle("DittoSubCardStyle"),
                Padding = new Thickness(16, 12, 16, 12),
                Opacity = row.IsUnlocked ? 1.0 : 0.78,
                Child = grid
            };
            RowsPanel.Children.Add(card);
        }
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _filter = tag;
            UpdateFilterButtons(animate: true);
            RenderRows();
            UiMotionHelper.FadeSlideIn(RowsPanel, fromY: 6, durationMs: 160);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderRows();

    private void ShowSecrets_Toggled(object sender, RoutedEventArgs e)
    {
        _showSecrets = ShowSecretsToggle.IsOn;
        RenderRows();
    }

    private void Sync_Click(object sender, RoutedEventArgs e)
    {
        var res = AchievementService.SyncFromExternalAndSaves(_vm.Config.Paths.DataDir, _vm.ActiveSavesPath);
        Reload();
        var isZh = _vm.Loc.IsChinese;
        var msg = (res.ImportedNew + res.Upgraded) > 0
            ? (isZh ? $"已同步：新增 {res.ImportedNew} 项，更新 {res.Upgraded} 项" : $"Synced: {res.ImportedNew} new, {res.Upgraded} updated")
            : (isZh ? $"已扫描 {res.SourcesScanned} 个来源，当前进度已是最新（存档进度会在启动游戏后自动同步）" : $"Scanned {res.SourcesScanned} sources, already up to date (save progress syncs in game)");
        _vm.ShowStatus(msg, (res.ImportedNew + res.Upgraded) > 0 ? "Success" : "Info");
    }

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        var isZh = _vm.Loc.IsChinese;
        var dlg = new ContentDialog
        {
            Title = isZh ? "备份并重置成就" : "Backup and reset achievements",
            Content = isZh
                ? "重置前会在数据目录生成时间戳备份，然后清空当前成就记录。"
                : "A timestamped backup will be saved before clearing local achievement progress.",
            PrimaryButtonText = isZh ? "备份并重置" : "Backup & reset",
            CloseButtonText = _vm.Loc.Get("CancelButton"),
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var backup = AchievementService.ResetWithBackup(_vm.Config.Paths.DataDir);
        Reload();
        var msg = backup is not null
            ? (isZh ? "已备份并重置成就进度" : "Achievements backed up and reset")
            : (isZh ? "成就进度已清空" : "Achievements cleared");
        _vm.ShowStatus(msg, "Success");
    }
}
