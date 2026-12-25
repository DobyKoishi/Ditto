using System.ComponentModel;
using Ditto.App.Helpers;
using Ditto.App.Pages;
using Ditto.App.ViewModels;
using Ditto.Core.Models;
using Ditto.Core.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;

namespace Ditto.App;

public sealed record SearchSuggestionItem(
    string PageTag,
    string TargetKey,
    string Glyph,
    string Title,
    string Category)
{
    public override string ToString() => Title;
}

public sealed partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppWindow _appWindow;
    private readonly DispatcherQueueTimer _toastTimer;
    private string? _pendingTargetKey;
    private bool _suppressSearchQuery;
    private readonly bool _forceOobe;

    public MainWindow(MainViewModel viewModel, bool forceOobe = false)
    {
        _vm = viewModel;
        _forceOobe = forceOobe;
        InitializeComponent();

        _vm.AttachDispatcher(DispatcherQueue);
        if (Content is FrameworkElement root)
        {
            root.DataContext = _vm;
            root.Loaded += (_, _) =>
            {
                UpdateTitleBarMetrics();
                UpdateTitleBarPassthrough();
                NavView.Focus(FocusState.Programmatic);
                if (_forceOobe || !_vm.Config.OobeCompleted)
                {
                    ShowOobe();
                }
            };
        }

        OobeHost.Completed += (_, startCompile) =>
        {
            SetOobeChromeHidden(false);
            NavView.Focus(FocusState.Programmatic);
            if (startCompile)
            {
                NavigateTo("system");
                _ = _vm.StartCompileAsync();
            }
        };

        TitleSearchBox.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            RefreshSearchSuggestions(TitleSearchBox.Text);
            TitleSearchBox.IsSuggestionListOpen = true;
        }), handledEventsToo: true);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop();

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Ditto.ico");
        if (File.Exists(icoPath))
        {
            _appWindow.SetIcon(icoPath);
        }
        var titlePng = Path.Combine(AppContext.BaseDirectory, "Assets", "DittoIcon-Title.png");
        if (!File.Exists(titlePng))
        {
            titlePng = Path.Combine(AppContext.BaseDirectory, "Assets", "DittoIcon-64.png");
        }
        if (File.Exists(titlePng))
        {
            TitleBarIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(titlePng));
        }

        _toastTimer = DispatcherQueue.CreateTimer();
        _toastTimer.Interval = TimeSpan.FromSeconds(3.2);
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) => HideToast();

        AppTitleBar.SizeChanged += (_, _) =>
        {
            UpdateTitleBarMetrics();
            AdjustSearchBoxWidth();
            UpdateTitleBarPassthrough();
        };

        RestoreWindowBounds();
        ApplyTheme(_vm.Config.Theme);
        _vm.ThemeChanged += (_, theme) => ApplyTheme(theme);
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.Loc.PropertyChanged += (_, _) => RefreshSearchSuggestions(TitleSearchBox.Text);

        ContentFrame.Navigated += OnContentFrameNavigated;
        Closed += OnWindowClosed;

        NavView.SelectedItem = NavItemHome;
        ContentFrame.Navigate(typeof(HomePage), null, new SuppressNavigationTransitionInfo());
        _ = _vm.RefreshSystemAsync();
    }

    public IntPtr WindowHandle => WindowNative.GetWindowHandle(this);

    public void ShowOobe()
    {
        SetOobeChromeHidden(true);
        OobeHost.Begin(_vm);
    }

    private void SetOobeChromeHidden(bool hidden)
    {
        var vis = hidden ? Visibility.Collapsed : Visibility.Visible;
        TitleBarIcon.Visibility = vis;
        TitleBarTitleText.Visibility = vis;
        TitleSearchBox.Visibility = vis;
        ThemeToggleButton.Visibility = vis;
        LangToggleButton.Visibility = vis;
        UpdateTitleBarPassthrough();
    }

    public void NavigateTo(string tag, string? targetKey = null)
    {
        var targetType = TagToPageType(tag);
        _pendingTargetKey = targetKey;

        var item = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string?)i.Tag == tag);
        if (item is not null)
        {
            NavView.SelectedItem = item;
        }
        else if (tag == "settings")
        {
            NavView.SelectedItem = NavItemSettings;
        }

        if (ContentFrame.CurrentSourcePageType == targetType && !string.IsNullOrEmpty(targetKey))
        {
            DispatchPendingTarget();
        }
    }

    public void MinimizeWindow()
    {
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Minimize();
        }
    }

    public void FocusSearchBox(string? initialQuery = null)
    {
        TitleSearchBox.Focus(FocusState.Programmatic);
        if (initialQuery is not null)
        {
            TitleSearchBox.Text = initialQuery;
        }
        RefreshSearchSuggestions(TitleSearchBox.Text);
        TitleSearchBox.IsSuggestionListOpen = true;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsStatusOpen) or nameof(MainViewModel.StatusMessage) or nameof(MainViewModel.StatusSeverity))
        {
            if (_vm.IsStatusOpen && !string.IsNullOrWhiteSpace(_vm.StatusMessage))
            {
                ShowToast(_vm.StatusMessage, _vm.StatusSeverity);
            }
            else if (!_vm.IsStatusOpen)
            {
                HideToast();
            }
        }
    }

    private void ShowToast(string message, string severity)
    {
        ToastMessage.Text = message;
        var (glyph, resKey) = severity switch
        {
            "Error" => ("\uE783", "DittoErrBrush"),
            "Warning" => ("\uE7BA", "DittoWarnBrush"),
            "Success" => ("\uE73E", "DittoOkBrush"),
            _ => ("\uE946", "DittoAccentTextBrush")
        };
        ToastIcon.Glyph = glyph;
        ToastIcon.Style = severity switch
        {
            "Error" => SettingControlFactory.GetStyle("DittoErrIconStyle"),
            "Warning" => SettingControlFactory.GetStyle("DittoWarnIconStyle"),
            "Success" => SettingControlFactory.GetStyle("DittoOkIconStyle"),
            _ => null
        };
        if (severity is not ("Error" or "Warning" or "Success"))
        {
            ToastIcon.Foreground = SettingControlFactory.ResolveThemeBrush(ToastIcon, resKey);
        }

        FloatingToast.Visibility = Visibility.Visible;
        FloatingToast.IsHitTestVisible = true;
        UiMotionHelper.FadeSlideIn(FloatingToast, fromY: 12, durationMs: 200);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        FloatingToast.Visibility = Visibility.Collapsed;
        FloatingToast.IsHitTestVisible = false;
        if (_vm.IsStatusOpen)
        {
            _vm.IsStatusOpen = false;
        }
    }

    private void ToastCloseBtn_Click(object sender, RoutedEventArgs e) => HideToast();

    private void OnContentFrameNavigated(object sender, NavigationEventArgs e)
    {
        if (!string.IsNullOrEmpty(_pendingTargetKey))
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, DispatchPendingTarget);
        }
    }

    private void DispatchPendingTarget()
    {
        var key = _pendingTargetKey;
        if (string.IsNullOrEmpty(key)) return;
        _pendingTargetKey = null;

        if (ContentFrame.Content is ISearchTargetPage page)
        {
            page.FocusSettingTarget(key);
        }
    }

    private void UpdateTitleBarMetrics()
    {
        try
        {
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var scale = (Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            var rightInsetDip = Math.Max(142.0, _appWindow.TitleBar.RightInset / scale + 6.0);
            var leftInsetDip = Math.Max(14.0, _appWindow.TitleBar.LeftInset / scale + 14.0);
            AppTitleBar.Padding = new Thickness(leftInsetDip, 0, rightInsetDip, 0);
        }
        catch
        {
            // Keep default XAML padding on hosts without TitleBar inset metrics.
        }
    }

    private void AdjustSearchBoxWidth()
    {
        var avail = AppTitleBar.ActualWidth - 360;
        if (avail > 0)
        {
            TitleSearchBox.Width = Math.Clamp(avail, 220, 440);
        }
    }

    private void UpdateTitleBarPassthrough()
    {
        try
        {
            var scale = (Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 1.0;
            var source = InputNonClientPointerSource.GetForWindowId(_appWindow.Id);
            var rects = new List<RectInt32>();

            AddPassthroughRect(rects, TitleSearchBox, scale);
            AddPassthroughRect(rects, ThemeToggleButton, scale);
            AddPassthroughRect(rects, LangToggleButton, scale);
            if (OobeHost.Visibility == Visibility.Visible)
            {
                AddPassthroughRect(rects, OobeHost.LanguageButton, scale);
            }

            source.SetRegionRects(NonClientRegionKind.Passthrough, [.. rects]);
        }
        catch
        {
            // Older hosts may not expose passthrough regions; SetTitleBar still handles clicks.
        }
    }

    private void AddPassthroughRect(List<RectInt32> rects, FrameworkElement el, double scale)
    {
        if (el.ActualWidth <= 0 || el.ActualHeight <= 0) return;
        var transform = el.TransformToVisual(AppTitleBar);
        var pt = transform.TransformPoint(new Point(0, 0));
        rects.Add(new RectInt32(
            (int)Math.Round(pt.X * scale),
            (int)Math.Round(pt.Y * scale),
            (int)Math.Round(el.ActualWidth * scale),
            (int)Math.Round(el.ActualHeight * scale)));
    }

    private void RefreshSearchSuggestions(string? query)
    {
        var isZh = _vm.Loc.IsChinese;
        var hits = SearchIndexService.Search(query, 14);
        var items = hits.Select(h => new SearchSuggestionItem(
            h.PageTag,
            h.TargetKey,
            h.IconGlyph,
            h.GetTitle(isZh),
            h.GetCategory(isZh))).ToList();
        TitleSearchBox.ItemsSource = items;
    }

    private void FocusSearchAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        FocusSearchBox();
        args.Handled = true;
    }

    private void TitleSearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        // Do NOT open dropdown on focus alone (prevents phantom popup when clicking sidebar tabs).
        // Dropdown opens explicitly on PointerPressed, Ctrl+K / Ctrl+F, or UserInput TextChanged.
    }

    private void TitleSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_suppressSearchQuery) return;
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            RefreshSearchSuggestions(sender.Text);
            sender.IsSuggestionListOpen = true;
        }
    }

    private void TitleSearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        // Navigation executes on QuerySubmitted (Enter or click) so arrow-key browsing stays open.
    }

    private void TitleSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is SearchSuggestionItem chosen)
        {
            ExecuteSearchNavigation(chosen);
            return;
        }

        var first = SearchIndexService.Search(args.QueryText, 1).FirstOrDefault();
        if (first is not null)
        {
            var isZh = _vm.Loc.IsChinese;
            ExecuteSearchNavigation(new SearchSuggestionItem(first.PageTag, first.TargetKey, first.IconGlyph, first.GetTitle(isZh), first.GetCategory(isZh)));
        }
    }

    private void ExecuteSearchNavigation(SearchSuggestionItem item)
    {
        _suppressSearchQuery = true;
        try
        {
            TitleSearchBox.Text = string.Empty;
            TitleSearchBox.IsSuggestionListOpen = false;
        }
        finally
        {
            _suppressSearchQuery = false;
        }

        NavigateTo(item.PageTag, item.TargetKey);
    }

    private void ApplyTheme(AppThemePreference pref)
    {
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = pref switch
            {
                AppThemePreference.Light => ElementTheme.Light,
                AppThemePreference.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
        }

        ThemeIcon.Glyph = pref switch
        {
            AppThemePreference.Light => "\uE706",
            AppThemePreference.Dark => "\uE708",
            _ => "\uE793"
        };

        var isDark = pref == AppThemePreference.Dark ||
            (pref == AppThemePreference.System &&
             Content is FrameworkElement fe && fe.ActualTheme == ElementTheme.Dark);
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var tb = _appWindow.TitleBar;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            tb.ButtonForegroundColor = isDark ? Colors.White : Colors.Black;
        }
    }

    private void RestoreWindowBounds()
    {
        if (!_vm.Config.RememberWindowState)
        {
            _appWindow.Resize(new SizeInt32(1280, 840));
            return;
        }

        var state = LauncherConfigStore.LoadWindowState();
        var w = Math.Clamp(state.Width, 980, 3840);
        var h = Math.Clamp(state.Height, 660, 2160);
        _appWindow.Resize(new SizeInt32(w, h));

        var display = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        if (display is not null)
        {
            var area = display.WorkArea;
            var x = Math.Clamp(state.X, area.X, Math.Max(area.X, area.X + area.Width - 200));
            var y = Math.Clamp(state.Y, area.Y, Math.Max(area.Y, area.Y + area.Height - 120));
            _appWindow.Move(new PointInt32(x, y));
        }

        if (state.Maximized && _appWindow.Presenter is OverlappedPresenter p)
        {
            p.Maximize();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (!_vm.Config.RememberWindowState) return;
        var pos = _appWindow.Position;
        var size = _appWindow.Size;
        var maximized = _appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        LauncherConfigStore.SaveWindowState(new WindowStateData
        {
            X = pos.X,
            Y = pos.Y,
            Width = size.Width,
            Height = size.Height,
            Maximized = maximized
        });
    }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var next = _vm.Config.Theme switch
        {
            AppThemePreference.System => AppThemePreference.Light,
            AppThemePreference.Light => AppThemePreference.Dark,
            _ => AppThemePreference.System
        };
        _vm.SetTheme(next);
    }

    private void LangToggleButton_Click(object sender, RoutedEventArgs e) => _vm.ToggleLanguage();

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            ContentFrame.Navigate(typeof(SettingsPage), null, new EntranceNavigationTransitionInfo());
            return;
        }

        var tag = (args.SelectedItem as NavigationViewItem)?.Tag?.ToString();
        var target = TagToPageType(tag);
        if (ContentFrame.CurrentSourcePageType != target)
        {
            ContentFrame.Navigate(target, null, new EntranceNavigationTransitionInfo());
        }
    }

    private static Type TagToPageType(string? tag) => tag switch
    {
        "home" => typeof(HomePage),
        "graphics" => typeof(GraphicsPage),
        "display" => typeof(DisplayPage),
        "controls" => typeof(ControlsPage),
        "mods" => typeof(ModsPage),
        "gallery" => typeof(GalleryPage),
        "achievements" => typeof(AchievementsPage),
        "saves" => typeof(SavesPage),
        "system" => typeof(SystemPage),
        "settings" => typeof(SettingsPage),
        _ => typeof(HomePage)
    };
}
