using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Ditto.Core.Models;
using Ditto.Core.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Ditto.App.Controls;

public sealed partial class OobeOverlay : UserControl
{
    private MainViewModel? _vm;
    private SystemSnapshot? _snapshot;
    private ExistingDittoState? _existing;
    private readonly List<MigrationSourceSummary> _sources = [];
    private MigrationSourceSummary? _selectedSource;
    private string _selectedFreshPresetId = PresetCatalog.SeriesXAdvancedId;
    private string _recommendedPresetId = PresetCatalog.SeriesXAdvancedId;
    private bool _cameFromImport;

    private bool _animating;
    private bool _hasStart;
    private TimeSpan _startTime;
    private bool _inHeroSequence;
    private bool _headlineBuilt;
    private bool _finishing;
    private readonly List<(TextBlock Text, TranslateTransform Offset, ScaleTransform Scale)> _headlineWords = [];

    public event EventHandler? Exiting;
    public event EventHandler<bool>? Completed;
    public Button LanguageButton => OobeLangToggleBtn;

    public OobeOverlay()
    {
        InitializeComponent();
        var titlePng = Path.Combine(AppContext.BaseDirectory, "Assets", "DittoIcon-Title.png");
        if (File.Exists(titlePng))
        {
            var img = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(titlePng));
            SetupIcon.Source = img;
            ReturningIcon.Source = img;
        }

        Unloaded += (_, _) => StopAnimation();
    }

    public async void Begin(MainViewModel vm)
    {
        _vm = vm;
        _vm.Loc.PropertyChanged += OnLocChanged;
        Visibility = Visibility.Visible;

        FluidBloomHost.Opacity = 0;
        FluidBloomScale.ScaleX = 0.25;
        FluidBloomScale.ScaleY = 0.25;
        OobeLangToggleBtn.Opacity = 0;
        OobeLangToggleBtn.IsHitTestVisible = false;

        RabbitStage.Visibility = Visibility.Visible;
        RabbitLoader.Opacity = 1;
        RabbitLoader.ResetToCrimsonRunner();
        RabbitLift.Y = 0;
        RabbitScale.ScaleX = 1;
        RabbitScale.ScaleY = 1;

        HeroWelcomeStage.Visibility = Visibility.Collapsed;
        HeroNextBtn.Opacity = 0;
        HeroNextOffset.Y = 8;
        _headlineBuilt = false;
        _headlineWords.Clear();
        HeadlineWordsPanel.Children.Clear();

        SetupStage.Visibility = Visibility.Collapsed;
        SetupStage.Opacity = 0;
        ShowSubView(ChooseView, animate: false);

        _inHeroSequence = false;
        ApplyLocalization();
        RabbitLoader.Start();

        var minDelay = Task.Delay(1350);
        var scanTask = Task.Run(() =>
        {
            var snap = SystemHealthService.Collect(vm.Config);
            var siblings = MigrationImportService.DetectSiblingSources();
            var existing = MigrationImportService.DetectExistingDittoState(vm.Config, snap);
            return (snap, siblings, existing);
        });

        await Task.WhenAll(minDelay, scanTask);
        var (detectedSnap, detectedSources, detectedExisting) = await scanTask;

        _snapshot = detectedSnap;
        _existing = detectedExisting;
        _sources.Clear();
        _sources.AddRange(detectedSources);
        _selectedSource = _sources.FirstOrDefault();

        var rec = AutoSettingsService.Recommend(_snapshot);
        _recommendedPresetId = rec.PresetId;
        _selectedFreshPresetId = rec.PresetId;
        FreshGameDirBox.Text = vm.Config.Paths.GameDir;

        PopulateWelcomeData();
        StartHeroSequence();
    }

    private void StartHeroSequence()
    {
        _inHeroSequence = true;
        _hasStart = false;
        if (!_animating)
        {
            _animating = true;
            CompositionTarget.Rendering += OnRendering;
        }
    }

    private void StopAnimation()
    {
        RabbitLoader.Stop();
        if (_animating)
        {
            CompositionTarget.Rendering -= OnRendering;
            _animating = false;
        }
    }

    private void OnRendering(object? sender, object e)
    {
        if (e is not RenderingEventArgs rea) return;
        if (!_hasStart)
        {
            _startTime = rea.RenderingTime;
            _hasStart = true;
        }

        var t = (rea.RenderingTime - _startTime).TotalSeconds;
        UpdateFluidMesh(t);

        if (!_inHeroSequence) return;

        // 0.00s - 0.60s: Explosive quartic ease-out crimson fluid bloom from center
        const double bloomEnd = 0.60;
        if (t <= bloomEnd)
        {
            var p = Math.Clamp(t / bloomEnd, 0.0, 1.0);
            var ease = 1.0 - Math.Pow(1.0 - p, 4.0);
            FluidBloomHost.Opacity = Math.Clamp(p * 2.0, 0.0, 1.0);
            var sc = 0.25 + ease * 1.65;
            FluidBloomScale.ScaleX = sc;
            FluidBloomScale.ScaleY = sc;
        }
        else
        {
            FluidBloomHost.Opacity = 1.0;
            FluidBloomScale.ScaleX = 1.9;
            FluidBloomScale.ScaleY = 1.9;
        }

        // 0.12s - 0.62s: Smooth pose & crimson->white morph (zero snap!)
        if (t >= 0.12 && t <= 0.62)
        {
            RabbitLoader.TransitionToMark((t - 0.12) / 0.50);
        }
        else if (t > 0.62 && t < 1.28)
        {
            RabbitLoader.TransitionToMark(1.0);
        }

        // 1.28s - 1.64s: White mark lifts and fades out cleanly
        if (t >= 1.28 && t < 1.64)
        {
            var p = Math.Clamp((t - 1.28) / 0.36, 0.0, 1.0);
            var ease = p * p;
            RabbitLoader.Opacity = 1.0 - ease;
            RabbitLift.Y = -16.0 * ease;
            RabbitScale.ScaleX = 1.0 + 0.05 * ease;
            RabbitScale.ScaleY = 1.0 + 0.05 * ease;
        }
        else if (t >= 1.64 && RabbitStage.Visibility == Visibility.Visible)
        {
            RabbitStage.Visibility = Visibility.Collapsed;
        }

        // 1.70s+: Bare Hero Welcome headline staggered word reveal + frosted arrow CTA
        if (t >= 1.70)
        {
            if (!_headlineBuilt)
            {
                BuildHeadlineWords();
                HeroWelcomeStage.Visibility = Visibility.Visible;
                OobeLangToggleBtn.IsHitTestVisible = true;
            }

            OobeLangToggleBtn.Opacity = Math.Clamp((t - 1.70) / 0.45, 0.0, 1.0);

            for (var i = 0; i < _headlineWords.Count; i++)
            {
                var wordStart = 1.72 + i * 0.12;
                var wp = Math.Clamp((t - wordStart) / 0.52, 0.0, 1.0);
                var wease = 1.0 - Math.Pow(1.0 - wp, 3.0);
                var (tb, off, sc) = _headlineWords[i];
                tb.Opacity = wease;
                off.Y = 14.0 * (1.0 - wease);
                sc.ScaleX = 0.96 + 0.04 * wease;
                sc.ScaleY = 0.96 + 0.04 * wease;
            }

            var ctaStart = 1.72 + _headlineWords.Count * 0.12 + 0.25;
            var cp = Math.Clamp((t - ctaStart) / 0.52, 0.0, 1.0);
            var cease = 1.0 - Math.Pow(1.0 - cp, 3.0);
            HeroNextBtn.Opacity = cease;
            HeroNextOffset.Y = 8.0 * (1.0 - cease);
        }

        if (SetupStage.Visibility == Visibility.Visible && SetupStage.Opacity < 1.0)
        {
            SetupStage.Opacity = Math.Min(1.0, SetupStage.Opacity + 0.10);
        }
    }

    private void UpdateFluidMesh(double t)
    {
        var w = Math.Max(800.0, ActualWidth);
        var h = Math.Max(600.0, ActualHeight);

        PlaceBlob(BlobDeep, w * (0.18 + 0.14 * Math.Sin(t * 0.31)), h * (0.22 + 0.16 * Math.Cos(t * 0.23)));
        PlaceBlob(BlobCrimson, w * (0.52 + 0.16 * Math.Cos(t * 0.27)), h * (0.48 + 0.18 * Math.Sin(t * 0.21)));
        PlaceBlob(BlobRuby, w * (0.82 + 0.14 * Math.Sin(t * 0.36 + 1.4)), h * (0.30 + 0.20 * Math.Cos(t * 0.29)));
        PlaceBlob(BlobCoral, w * (0.68 + 0.18 * Math.Cos(t * 0.41 + 2.2)), h * (0.76 + 0.16 * Math.Sin(t * 0.33)));
        PlaceBlob(BlobRose, w * (0.24 + 0.18 * Math.Sin(t * 0.46 + 0.7)), h * (0.78 + 0.14 * Math.Cos(t * 0.38)));
    }

    private static void PlaceBlob(FrameworkElement el, double centerX, double centerY)
    {
        Canvas.SetLeft(el, centerX - el.Width * 0.5);
        Canvas.SetTop(el, centerY - el.Height * 0.5);
    }

    private void BuildHeadlineWords()
    {
        _headlineBuilt = true;
        _headlineWords.Clear();
        HeadlineWordsPanel.Children.Clear();

        var isZh = _vm?.Loc.IsChinese ?? true;
        string[] words = isZh ? ["欢迎使用", "Ditto"] : ["Welcome", "to", "Ditto."];
        HeadlineWordsPanel.Spacing = isZh ? 10 : 14;

        foreach (var word in words)
        {
            var offset = new TranslateTransform { Y = 14 };
            var scale = new ScaleTransform { ScaleX = 0.96, ScaleY = 0.96 };
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(offset);

            var tb = new TextBlock
            {
                Text = word,
                FontSize = 52,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                CharacterSpacing = isZh ? 0 : -25,
                Foreground = new SolidColorBrush(Colors.White),
                Opacity = 0,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                RenderTransform = group
            };
            HeadlineWordsPanel.Children.Add(tb);
            _headlineWords.Add((tb, offset, scale));
        }
    }

    private void HeroNextBtn_Click(object sender, RoutedEventArgs e)
    {
        UiMotionHelper.FadeSlideOut(HeroWelcomeStage, toY: -10, durationMs: 160, onCompleted: () =>
        {
            HeroWelcomeStage.Visibility = Visibility.Collapsed;
            HeroWelcomeStage.Opacity = 1;
            if (HeroWelcomeStage.RenderTransform is TranslateTransform ht) ht.Y = 0;

            SetupStage.Visibility = Visibility.Visible;
            UiMotionHelper.FadeSlideIn(SetupStage, fromY: 14, durationMs: 240);

            if (_existing?.HasExistingConfig == true)
            {
                PopulateReturningSummary();
                ShowSubView(ReturningView);
            }
            else
            {
                ShowSubView(ChooseView);
            }
        });
    }

    private void OnLocChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ApplyLocalization();
        PopulateWelcomeData();
        PopulateReturningSummary();
        if (_headlineBuilt)
        {
            BuildHeadlineWords();
            foreach (var (tb, off, sc) in _headlineWords)
            {
                tb.Opacity = 1;
                off.Y = 0;
                sc.ScaleX = 1;
                sc.ScaleY = 1;
            }
        }
    }

    private void ApplyLocalization()
    {
        if (_vm is null) return;
        var loc = _vm.Loc;
        var isZh = loc.IsChinese;

        OobeLangToggleBtn.Content = loc.ToggleLanguageLabel;
        WelcomeTitleText.Text = loc.Get("OobeWelcomeTitle");
        ImportCardTitle.Text = loc.Get("OobeImportCardTitle");
        ImportCardBody.Text = loc.Get("OobeImportCardBody");
        FreshCardTitle.Text = loc.Get("OobeFreshCardTitle");
        FreshCardBody.Text = loc.Get("OobeFreshCardBody");

        ReturningTitleText.Text = isZh ? "检测到你之前已配置过 Ditto" : "Seems like you already configured Ditto before";
        ReturningBodyText.Text = isZh
            ? "已找到本地配置与路径，你可以直接进入 Ditto 或重新进行设置。"
            : "Your existing configuration was found locally. Jump right back in or reconfigure setup.";
        ReturningEnterBtn.Content = isZh ? "直接进入 Ditto" : "Enter Ditto";
        ReturningReconfigBtn.Content = isZh ? "重新配置" : "Reconfigure";

        ImportViewTitle.Text = loc.Get("OobeImportCardTitle");
        ImportStandaloneNoteText.Text = loc.Get("OobeStandaloneNote");
        DetectedSourcesLabel.Text = loc.Get("OobeDetectedSourcesLabel");
        BrowseSourceBtn.Content = loc.Get("OobePickFolderButton");
        NoSourcesText.Text = loc.Get("OobeNoSourcesFound");
        CopySettingsCheck.Content = loc.Get("OobeIncludeSettings");
        CopySavesCheck.Content = loc.Get("OobeIncludeSaves");
        CopyBindingsCheck.Content = loc.Get("OobeIncludeBindings");
        ImportBackBtn.Content = loc.Get("OobeBackButton");
        DoImportBtn.Content = loc.Get("OobeImportAction");

        FreshViewTitle.Text = loc.Get("OobeFreshCardTitle");
        FreshGameDirBox.Header = loc.Get("OobeGameDirLabel");
        FreshBrowseGameBtn.Content = loc.Get("BrowseButton");
        FreshPresetLabel.Text = loc.Get("OobePresetLabel");
        FreshPresetSSub.Text = loc.Get("preset_series_s_desc");
        FreshPresetXSub.Text = loc.Get("preset_series_x_desc");
        FreshPresetAdvSub.Text = loc.Get("preset_series_x_adv_desc");
        FreshPresetProSub.Text = loc.Get("preset_ps5_pro_desc");
        FreshBackBtn.Content = loc.Get("OobeBackButton");
        DoFreshBtn.Content = loc.Get("OobeFreshAction");

        CompileTitleText.Text = loc.Get("OobeCompileTitle");
        CompileBodyText.Text = loc.Get("OobeCompileBody");
        CompileNowBtn.Content = loc.Get("OobeCompileNowButton");
        CompileLaterBtn.Content = loc.Get("OobeCompileLaterButton");
        PackTitleText.Text = loc.Get("OobePackTitle");
        PackBodyText.Text = loc.Get("OobePackBody");
        PackRetryBtn.Content = loc.Get("OobePackRetryButton");
        PackCancelBtn.Content = loc.Get("CancelButton");
        CompileSummaryText.Text = _cameFromImport
            ? loc.Get("OobeCompileSummaryImported")
            : loc.Get("OobeCompileSummaryFresh");
    }

    private void PopulateReturningSummary()
    {
        if (_vm is null || _existing is null) return;
        var isZh = _vm.Loc.IsChinese;
        ReturningSummaryPanel.Children.Clear();

        void AddRow(string label, string value)
        {
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xD8, 0xC6, 0xCA)) });
            var valTb = new TextBlock { Text = value, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White) };
            Grid.SetColumn(valTb, 1);
            g.Children.Add(valTb);
            ReturningSummaryPanel.Children.Add(g);
        }

        if (!string.IsNullOrWhiteSpace(_existing.GameDir))
        {
            AddRow(isZh ? "游戏目录" : "Game directory", Path.GetFileName(_existing.GameDir));
        }
        if (!string.IsNullOrWhiteSpace(_existing.ActivePresetName))
        {
            AddRow(isZh ? "当前预设" : "Active preset", PresetDisplayName(_existing.ActivePresetName));
        }
        AddRow(isZh ? "存档文件" : "Save files", isZh ? $"{_existing.SaveFileCount} 个" : $"{_existing.SaveFileCount}");
        var cacheText = _existing.HasCompiledCache
            ? (isZh
                ? $"已编译（{_existing.PipelineCacheFiles} 管线 / {_existing.ShaderCacheFiles} 着色器）"
                : $"Compiled ({_existing.PipelineCacheFiles} pipelines / {_existing.ShaderCacheFiles} shaders)")
            : (isZh ? "尚未编译" : "Not compiled yet");
        AddRow(isZh ? "缓存状态" : "Shader & pipeline cache", cacheText);
    }

    private void PopulateWelcomeData()
    {
        if (_vm is null) return;
        HardwarePillText.Text = _snapshot is not null
            ? $"{_snapshot.GpuName} ({_snapshot.GpuVramGb:0.0} GB)  ·  {_snapshot.TotalRamGb:0} GB RAM"
            : _vm.Loc.Get("OobeHardwareDetected");

        if (_sources.Count > 0)
        {
            ImportDetectedText.Visibility = Visibility.Visible;
            ImportDetectedText.Text = string.Join(" / ", _sources.Select(s => s.Label).Distinct());
        }
        else
        {
            ImportDetectedText.Visibility = Visibility.Collapsed;
        }

        FreshRecText.Text = $"{_vm.Loc.Get("OobeRecommendedBadge")}: {PresetDisplayName(_recommendedPresetId)}";
        RenderSourcesList();
        HighlightFreshPresetButtons();
    }

    private void RenderSourcesList()
    {
        SourcesListPanel.Children.Clear();
        NoSourcesText.Visibility = _sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DoImportBtn.IsEnabled = _selectedSource is not null;

        var selectedStyle = (Style)Application.Current.Resources["DittoPresetActiveButtonStyle"];
        var normalStyle = (Style)Application.Current.Resources["DittoPresetButtonStyle"];

        foreach (var src in _sources)
        {
            var isSelected = _selectedSource is not null &&
                string.Equals(_selectedSource.SourceDir, src.SourceDir, StringComparison.OrdinalIgnoreCase);

            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(src.DisplaySummary)) details.Add(src.DisplaySummary);
            if (src.SaveFileCount > 0) details.Add(_vm!.Loc.IsChinese ? $"{src.SaveFileCount} 个存档文件" : $"{src.SaveFileCount} save files");
            if (!string.IsNullOrWhiteSpace(src.GameDir)) details.Add(Path.GetFileName(src.GameDir));

            var titleTb = new TextBlock
            {
                Text = $"{src.Label}  ({src.SourceDir})",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var subTb = new TextBlock
            {
                Text = string.Join("  ·  ", details),
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            if (!isSelected)
            {
                subTb.Style = (Style)Application.Current.Resources["DittoSecondaryTextStyle"];
            }

            var stack = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Stretch };
            stack.Children.Add(titleTb);
            if (details.Count > 0) stack.Children.Add(subTb);

            var btn = new Button
            {
                Content = stack,
                Style = isSelected ? selectedStyle : normalStyle,
                Tag = src,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(14, 10, 14, 10),
                MinHeight = 58
            };
            btn.Click += (_, _) =>
            {
                _selectedSource = src;
                ImportErrorText.Visibility = Visibility.Collapsed;
                RenderSourcesList();
            };
            SourcesListPanel.Children.Add(btn);
        }
    }

    private void HighlightFreshPresetButtons()
    {
        var active = (Style)Application.Current.Resources["DittoPresetActiveButtonStyle"];
        var normal = (Style)Application.Current.Resources["DittoPresetButtonStyle"];

        foreach (var (btn, sub, id) in new[]
        {
            (FreshPresetS, FreshPresetSSub, PresetCatalog.SeriesSId),
            (FreshPresetX, FreshPresetXSub, PresetCatalog.SeriesXId),
            (FreshPresetAdv, FreshPresetAdvSub, PresetCatalog.SeriesXAdvancedId),
            (FreshPresetPro, FreshPresetProSub, PresetCatalog.Ps5ProId)
        })
        {
            var isSel = string.Equals(_selectedFreshPresetId, id, StringComparison.OrdinalIgnoreCase);
            btn.Style = isSel ? active : normal;
            if (isSel)
            {
                sub.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xF0, 0xF1));
            }
            else
            {
                sub.ClearValue(TextBlock.ForegroundProperty);
            }
        }
    }

    private void ShowSubView(FrameworkElement view, bool animate = true)
    {
        ReturningView.Visibility = view == ReturningView ? Visibility.Visible : Visibility.Collapsed;
        ChooseView.Visibility = view == ChooseView ? Visibility.Visible : Visibility.Collapsed;
        ImportView.Visibility = view == ImportView ? Visibility.Visible : Visibility.Collapsed;
        FreshView.Visibility = view == FreshView ? Visibility.Visible : Visibility.Collapsed;
        PreparePackView.Visibility = view == PreparePackView ? Visibility.Visible : Visibility.Collapsed;
        CompilePromptView.Visibility = view == CompilePromptView ? Visibility.Visible : Visibility.Collapsed;
        if (animate) UiMotionHelper.FadeSlideIn(view, fromY: 12, durationMs: 220);
    }

    private void OobeLangToggleBtn_Click(object sender, RoutedEventArgs e) => _vm?.ToggleLanguage();
    private void ReturningReconfig_Click(object sender, RoutedEventArgs e) => ShowSubView(ChooseView);

    private async void ReturningEnter_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null && NeedsCoreAssetPrep(_vm.Config))
        {
            _cameFromImport = false;
            await RunOobePackBuildAsync();
            return;
        }
        if (_existing?.HasCompiledCache == true)
        {
            FinishOobe(startCompile: false);
        }
        else
        {
            _cameFromImport = false;
            CompileSummaryText.Text = _vm!.Loc.Get("OobeCompileSummaryFresh");
            ShowSubView(CompilePromptView);
        }
    }

    private void OpenImportView_Click(object sender, RoutedEventArgs e)
    {
        ImportErrorText.Visibility = Visibility.Collapsed;
        RenderSourcesList();
        ShowSubView(ImportView);
    }

    private void OpenFreshView_Click(object sender, RoutedEventArgs e)
    {
        HighlightFreshPresetButtons();
        ShowSubView(FreshView);
    }

    private void BackToChoose_Click(object sender, RoutedEventArgs e) => ShowSubView(ChooseView);

    private void FreshPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _selectedFreshPresetId = tag;
            HighlightFreshPresetButtons();
        }
    }

    private async void BrowseSourceFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (string.IsNullOrWhiteSpace(path)) return;
        var scanned = MigrationImportService.ScanSourceFolder(path);
        if (scanned is null)
        {
            ImportErrorText.Text = _vm!.Loc.IsChinese
                ? "所选目录未检测到 VODKA 或 LMB 数据文件 (lmb.toml / data\\7952987A\\settings.ini)。"
                : "No VODKA or LMB data found in the selected folder (lmb.toml / data\\7952987A\\settings.ini).";
            ImportErrorText.Visibility = Visibility.Visible;
            return;
        }

        ImportErrorText.Visibility = Visibility.Collapsed;
        var existing = _sources.FirstOrDefault(s => string.Equals(s.SourceDir, scanned.SourceDir, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            _sources.Insert(0, scanned);
        }
        _selectedSource = existing ?? scanned;
        RenderSourcesList();
    }

    private async void BrowseFreshGameDir_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (!string.IsNullOrWhiteSpace(path))
        {
            FreshGameDirBox.Text = path;
        }
    }

    private async void DoImport_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _selectedSource is null) return;
        try
        {
            var opts = new MigrationImportOptions(
                CopySettings: CopySettingsCheck.IsChecked == true,
                CopySaves: CopySavesCheck.IsChecked == true,
                CopyBindings: CopyBindingsCheck.IsChecked == true,
                ApplyGameDir: true);

            if (string.IsNullOrWhiteSpace(_vm.Config.Paths.DataDir))
            {
                _vm.Config.Paths.DataDir = Path.Combine(
                    string.IsNullOrWhiteSpace(_vm.Config.Paths.RuntimeExe)
                        ? LauncherConfigStore.GetConfigDirectory()
                        : Path.GetDirectoryName(RuntimeLaunchBuilder.GetRuntimeRoot(_vm.Config.Paths.RuntimeExe)) ?? LauncherConfigStore.GetConfigDirectory(),
                    "ditto-data", "data");
            }

            var result = MigrationImportService.ImportCopyIntoDitto(
                _selectedSource,
                _vm.Config.Paths.DataDir,
                _vm.Config.Paths.BindingsPath,
                opts);

            if (result.AppliedGameDir && !string.IsNullOrWhiteSpace(result.GameDir))
            {
                _vm.Config.Paths.GameDir = result.GameDir;
            }
            if (!string.IsNullOrWhiteSpace(_selectedSource.ConsoleProfile))
            {
                _vm.Config.Launch.ConsoleProfile = _selectedSource.ConsoleProfile;
            }

            _vm.SaveConfig();
            _vm.ReloadSettingsAndBindings();
            _vm.RefreshSaves();
            _vm.RefreshMods();

            _cameFromImport = true;
            if (NeedsCoreAssetPrep(_vm.Config))
            {
                await RunOobePackBuildAsync();
                return;
            }

            // Skip compile prompt automatically if shader/pipeline caches are already compiled.
            if (MigrationImportService.DetectExistingDittoState(_vm.Config, _snapshot).HasCompiledCache)
            {
                FinishOobe(startCompile: false);
                return;
            }

            CompileSummaryText.Text = _vm.Loc.Get("OobeCompileSummaryImported");
            ShowSubView(CompilePromptView);
        }
        catch (Exception ex)
        {
            ImportErrorText.Text = ex.Message;
            ImportErrorText.Visibility = Visibility.Visible;
        }
    }

    private async void DoFresh_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var gameDir = FreshGameDirBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            _vm.Config.Paths.GameDir = gameDir;
        }
        _vm.SaveConfig();
        _vm.ApplyPreset(_selectedFreshPresetId);

        _cameFromImport = false;
        if (NeedsCoreAssetPrep(_vm.Config))
        {
            await RunOobePackBuildAsync();
            return;
        }

        if (MigrationImportService.DetectExistingDittoState(_vm.Config, _snapshot).HasCompiledCache)
        {
            FinishOobe(startCompile: false);
            return;
        }

        CompileSummaryText.Text = _vm.Loc.Get("OobeCompileSummaryFresh");
        ShowSubView(CompilePromptView);
    }

    private static bool NeedsCoreAssetPrep(LauncherConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Paths.GameDir) ||
            !File.Exists(Path.Combine(config.Paths.GameDir, RuntimeLaunchBuilder.GameExecutableName)))
        {
            return false;
        }

        var needsExe = !File.Exists(config.Paths.RuntimeExe) &&
                       RuntimeLaunchBuilder.TryFindCoreBuilderExe(config.Paths.RuntimeExe) is not null;
        var coreDir = RuntimeLibraryService.ResolveRuntimeBinDirectory(config.Paths.RuntimeExe);
        var needsPack = (string.IsNullOrWhiteSpace(coreDir) || !File.Exists(Path.Combine(coreDir, "render.pack"))) &&
                        RuntimeLaunchBuilder.TryFindPackerExe(config.Paths.RuntimeExe) is not null;
        return needsExe || needsPack;
    }

    private async Task RunOobePackBuildAsync()
    {
        if (_vm is null) return;
        ShowSubView(PreparePackView);
        PackRetryBtn.Visibility = Visibility.Collapsed;
        PackCancelBtn.Content = _vm.Loc.Get("CancelButton");
        var vendor = RuntimeLaunchBuilder.ResolveGpuPackVendorTag(_snapshot?.GpuName).ToUpperInvariant();
        var gpuLabel = _snapshot is not null ? $"{_snapshot.GpuName} ({vendor})" : vendor;
        PackGpuTargetText.Text = _vm.Loc.IsChinese ? $"目标显卡：{gpuLabel}" : $"Target GPU: {gpuLabel}";
        PackProgressBar.IsIndeterminate = true;
        PackProgressBar.Value = 0;
        PackStatusText.Text = _vm.Loc.IsChinese ? "正在准备核心运行文件..." : "Preparing core files...";

        void OnVmProgress(object? s, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(MainViewModel.PackBuildPercent) or nameof(MainViewModel.PackBuildStatusText))
            {
                if (_vm.PackBuildPercent > 0)
                {
                    PackProgressBar.IsIndeterminate = false;
                    PackProgressBar.Value = _vm.PackBuildPercent;
                }
                if (!string.IsNullOrWhiteSpace(_vm.PackBuildStatusText))
                {
                    PackStatusText.Text = _vm.PackBuildStatusText;
                }
            }
        }

        _vm.PropertyChanged += OnVmProgress;
        try
        {
            var ok = await _vm.EnsureCoreAssetsBuiltAsync();
            if (ok)
            {
                if (MigrationImportService.DetectExistingDittoState(_vm.Config, _snapshot).HasCompiledCache)
                {
                    FinishOobe(startCompile: false);
                    return;
                }
                CompileSummaryText.Text = _cameFromImport
                    ? _vm.Loc.Get("OobeCompileSummaryImported")
                    : _vm.Loc.Get("OobeCompileSummaryFresh");
                ShowSubView(CompilePromptView);
            }
            else
            {
                PackProgressBar.IsIndeterminate = false;
                PackRetryBtn.Visibility = Visibility.Visible;
                PackCancelBtn.Content = _vm.Loc.Get("OobeCompileLaterButton");
                if (string.IsNullOrWhiteSpace(PackStatusText.Text))
                {
                    PackStatusText.Text = _vm.Loc.Get("OobePackFailed");
                }
            }
        }
        finally
        {
            _vm.PropertyChanged -= OnVmProgress;
        }
    }

    private async void PackRetry_Click(object sender, RoutedEventArgs e) => await RunOobePackBuildAsync();

    private void PackCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.IsBuildingPack == true)
        {
            _vm.CancelPackBuild();
            return;
        }
        FinishOobe(startCompile: false);
    }

    private void CompileNow_Click(object sender, RoutedEventArgs e) => FinishOobe(startCompile: true);
    private void CompileLater_Click(object sender, RoutedEventArgs e) => FinishOobe(startCompile: false);

    private void FinishOobe(bool startCompile)
    {
        if (_finishing) return;
        _finishing = true;

        if (_vm is not null)
        {
            _vm.Loc.PropertyChanged -= OnLocChanged;
            _vm.Config.OobeCompleted = true;
            _vm.SaveConfig();
        }

        Exiting?.Invoke(this, EventArgs.Empty);

        UiMotionHelper.FadeScaleOut(OverlayRoot, toScale: 1.035, durationMs: 300, onCompleted: () =>
        {
            StopAnimation();
            Visibility = Visibility.Collapsed;
            OverlayRoot.Opacity = 1;
            if (OverlayRoot.RenderTransform is ScaleTransform st)
            {
                st.ScaleX = 1.0;
                st.ScaleY = 1.0;
            }
            _finishing = false;
            Completed?.Invoke(this, startCompile);
        });
    }

    private static string PresetDisplayName(string id) => id switch
    {
        PresetCatalog.SeriesSId => "Series S",
        PresetCatalog.SeriesXId => "Series X",
        PresetCatalog.SeriesXAdvancedId => "Series X Advanced",
        PresetCatalog.Ps5ProId => "PS5 Pro",
        _ => "Custom"
    };

    private static async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, App.MainWindowInstance.WindowHandle);
        }
        return (await picker.PickSingleFolderAsync())?.Path;
    }
}
