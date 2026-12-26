using Ditto.App.Helpers;
using Ditto.App.ViewModels;
using Ditto.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace Ditto.App.Pages;

public sealed partial class GalleryPage : Page, ISearchTargetPage
{
    private readonly MainViewModel _vm = App.ViewModel;
    private readonly List<GalleryPhotoItem> _photos = [];
    private int _activeIndex = -1;
    private int _lightboxLoadToken;
    private bool _lightboxClosing;

    public GalleryPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _vm.Loc.PropertyChanged += OnLocChanged;
            ApplyLabels();
            LoadPhotos();
            UiMotionHelper.StaggerEntrance(PhotosGrid, EmptyCard);
        };
        Unloaded += (_, _) => _vm.Loc.PropertyChanged -= OnLocChanged;
    }

    public void FocusSettingTarget(string targetKey)
    {
        // Nothing extra needed; landing on Gallery shows the grid directly.
    }

    private void OnLocChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ApplyLabels();
        UpdateStats();
    }

    private void ApplyLabels()
    {
        var isZh = _vm.Loc.IsChinese;
        GalleryTitleText.Text = isZh ? "相册" : "Gallery";
        ImportPhotosBtn.Content = isZh ? "从 VODKA / LMB 导入" : "Import from VODKA / LMB";
        OpenFolderBtn.Content = _vm.Loc.OpenFolderButton;
        RefreshBtn.Content = _vm.Loc.RefreshButton;
        EmptyTitleText.Text = isZh ? "还没有照片" : "No photos yet";
        EmptyBodyText.Text = isZh
            ? "在游戏内拍照模式保存截图后，照片会自动出现在此处，也可一键导入 VODKA / LMB 截图。"
            : "Photos saved in-game via Photo Mode appear here automatically, or import existing shots from VODKA / LMB.";
        LightboxOpenFolderBtn.Content = isZh ? "在资源管理器中显示" : "Show in Explorer";
        LightboxCopyBtn.Content = isZh ? "复制图片" : "Copy image";
        LightboxDeleteBtn.Content = _vm.Loc.DeleteButton;
    }

    private void LoadPhotos()
    {
        _photos.Clear();
        _photos.AddRange(GalleryService.ListPhotos(_vm.Config.Paths.DataDir));

        PhotosGrid.Items.Clear();
        foreach (var photo in _photos)
        {
            var bmp = new BitmapImage
            {
                DecodePixelWidth = 420,
                UriSource = new Uri(photo.FilePath)
            };

            var img = new Image
            {
                Source = bmp,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                Width = 280,
                Height = 158
            };
            var imgClip = new Border
            {
                CornerRadius = new CornerRadius(7, 7, 0, 0),
                Width = 280,
                Height = 158,
                Child = img
            };

            var info = new StackPanel
            {
                Padding = new Thickness(10, 7, 10, 8),
                Spacing = 2
            };
            info.Children.Add(new TextBlock
            {
                Text = photo.FileName,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Style = SettingControlFactory.GetStyle("DittoPrimaryTextStyle")
            });
            var meta = string.IsNullOrEmpty(photo.DimensionsText)
                ? photo.FileSizeText
                : $"{photo.DimensionsText} · {photo.FileSizeText}";
            info.Children.Add(new TextBlock
            {
                Text = $"{meta} · {photo.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}",
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Style = SettingControlFactory.GetStyle("DittoSecondaryTextStyle")
            });

            var stack = new StackPanel();
            stack.Children.Add(imgClip);
            stack.Children.Add(info);

            var card = new Border
            {
                Width = 280,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Style = SettingControlFactory.GetStyle("DittoCardStyle"),
                Padding = new Thickness(0),
                BackgroundTransition = new Microsoft.UI.Xaml.BrushTransition { Duration = TimeSpan.FromMilliseconds(140) },
                Tag = photo,
                Child = stack
            };
            card.PointerEntered += (_, _) => card.BorderBrush = SettingControlFactory.ResolveThemeBrush(card, "DittoAccentBrush");
            card.PointerExited += (_, _) => card.ClearValue(Border.BorderBrushProperty);
            PhotosGrid.Items.Add(card);
        }

        var empty = _photos.Count == 0;
        EmptyCard.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        PhotosGrid.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        UpdateStats();
    }

    private void UpdateStats()
    {
        var isZh = _vm.Loc.IsChinese;
        var dir = GalleryService.GetScreenshotsDirectory(_vm.Config.Paths.DataDir);
        GalleryStatsText.Text = isZh
            ? $"{_photos.Count} 张照片 · {dir}"
            : $"{_photos.Count} photos · {dir}";
    }

    private void PhotosGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is Border { Tag: GalleryPhotoItem item })
        {
            var idx = _photos.IndexOf(item);
            if (idx >= 0) OpenLightbox(idx);
        }
    }

    private void LightboxStage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        LightboxStage.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry
        {
            Rect = new Windows.Foundation.Rect(0, 0, Math.Max(0, e.NewSize.Width), Math.Max(0, e.NewSize.Height))
        };
    }

    private void UpdateLightboxMetadata(int index)
    {
        var photo = _photos[index];
        LightboxTitleText.Text = photo.FileName;
        var dims = string.IsNullOrEmpty(photo.DimensionsText) ? string.Empty : $"{photo.DimensionsText} · ";
        LightboxMetaText.Text = $"{dims}{photo.FileSizeText} · {photo.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        LightboxCounterText.Text = $"{index + 1} / {_photos.Count}";
        LightboxPrevBtn.IsEnabled = _photos.Count > 1;
        LightboxNextBtn.IsEnabled = _photos.Count > 1;
    }

    private void OpenLightbox(int index)
    {
        if (index < 0 || index >= _photos.Count) return;
        _lightboxClosing = false;
        _lightboxLoadToken++;
        _activeIndex = index;

        var photo = _photos[index];
        var bmp = new BitmapImage { DecodePixelWidth = 1920, UriSource = new Uri(photo.FilePath) };
        LightboxImageBack.Source = bmp;
        LightboxImageBack.Opacity = 1;
        if (LightboxImageBack.RenderTransform is Microsoft.UI.Xaml.Media.TranslateTransform bt) bt.X = 0;
        LightboxImageFront.Source = null;
        LightboxImageFront.Opacity = 0;

        UpdateLightboxMetadata(index);
        LightboxOverlay.Visibility = Visibility.Visible;
        UiMotionHelper.FadeSlideIn(LightboxOverlay, fromY: 8, durationMs: 180);
        LightboxOverlay.Focus(FocusState.Programmatic);
    }

    private void SwitchLightboxPhoto(int index, int direction)
    {
        if (index < 0 || index >= _photos.Count || index == _activeIndex) return;
        _activeIndex = index;
        var token = ++_lightboxLoadToken;
        UpdateLightboxMetadata(index);

        var photo = _photos[index];
        var nextBmp = new BitmapImage { DecodePixelWidth = 1920 };
        var transitioned = false;

        void RunTransition(bool succeeded)
        {
            if (transitioned || token != _lightboxLoadToken || _lightboxClosing) return;
            transitioned = true;
            if (!succeeded)
            {
                LightboxImageFront.Source = null;
                LightboxImageFront.Opacity = 0;
                return;
            }
            LightboxImageBack.Opacity = 1;
            UiMotionHelper.CrossfadePair(LightboxImageFront, LightboxImageBack, direction * 24, 180, onCompleted: () =>
            {
                if (token != _lightboxLoadToken || _lightboxClosing) return;
                LightboxImageBack.Source = nextBmp;
                LightboxImageBack.Opacity = 1;
                if (LightboxImageBack.RenderTransform is Microsoft.UI.Xaml.Media.TranslateTransform bt) bt.X = 0;
                LightboxImageFront.Source = null;
                LightboxImageFront.Opacity = 0;
                if (LightboxImageFront.RenderTransform is Microsoft.UI.Xaml.Media.TranslateTransform ft) ft.X = 0;
            });
        }

        nextBmp.ImageOpened += (_, _) => RunTransition(true);
        nextBmp.ImageFailed += (_, _) => RunTransition(false);

        // Attach to live Image BEFORE setting UriSource so WinUI 3 starts decoding and fires ImageOpened.
        LightboxImageFront.Opacity = 0;
        LightboxImageFront.Source = nextBmp;
        nextBmp.UriSource = new Uri(photo.FilePath);
        if (nextBmp.PixelWidth > 0)
        {
            RunTransition(true);
        }
    }

    private void CloseLightbox()
    {
        if (_lightboxClosing || LightboxOverlay.Visibility != Visibility.Visible) return;
        _lightboxClosing = true;
        _lightboxLoadToken++;
        UiMotionHelper.FadeSlideOut(LightboxOverlay, toY: 6, durationMs: 150, onCompleted: () =>
        {
            LightboxOverlay.Visibility = Visibility.Collapsed;
            LightboxOverlay.Opacity = 1;
            if (LightboxOverlay.RenderTransform is Microsoft.UI.Xaml.Media.TranslateTransform tt) tt.Y = 0;
            LightboxImageBack.Source = null;
            LightboxImageFront.Source = null;
            _activeIndex = -1;
            _lightboxClosing = false;
        });
    }

    private void LightboxClose_Click(object sender, RoutedEventArgs e) => CloseLightbox();

    private void LightboxPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_photos.Count <= 1) return;
        SwitchLightboxPhoto((_activeIndex - 1 + _photos.Count) % _photos.Count, direction: -1);
    }

    private void LightboxNext_Click(object sender, RoutedEventArgs e)
    {
        if (_photos.Count <= 1) return;
        SwitchLightboxPhoto((_activeIndex + 1) % _photos.Count, direction: 1);
    }

    private void LightboxOverlay_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                CloseLightbox();
                e.Handled = true;
                break;
            case VirtualKey.Left:
                LightboxPrev_Click(sender, new RoutedEventArgs());
                e.Handled = true;
                break;
            case VirtualKey.Right:
                LightboxNext_Click(sender, new RoutedEventArgs());
                e.Handled = true;
                break;
        }
    }

    private void LightboxReveal_Click(object sender, RoutedEventArgs e)
    {
        if (_activeIndex < 0 || _activeIndex >= _photos.Count) return;
        var path = _photos[_activeIndex].FilePath;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{path}\"",
            UseShellExecute = true
        });
    }

    private async void LightboxCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_activeIndex < 0 || _activeIndex >= _photos.Count) return;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(_photos[_activeIndex].FilePath);
            var pkg = new DataPackage();
            pkg.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(file));
            Clipboard.SetContent(pkg);
            _vm.ShowStatus(_vm.Loc.IsChinese ? "图片已复制到剪贴板" : "Image copied to clipboard", "Success");
        }
        catch (Exception ex)
        {
            _vm.ShowStatus(ex.Message, "Error");
        }
    }

    private async void LightboxDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_activeIndex < 0 || _activeIndex >= _photos.Count) return;
        var photo = _photos[_activeIndex];
        var isZh = _vm.Loc.IsChinese;
        var dlg = new ContentDialog
        {
            Title = isZh ? "删除照片" : "Delete photo",
            Content = isZh ? $"确定要删除 {photo.FileName} 吗？" : $"Delete {photo.FileName}?",
            PrimaryButtonText = _vm.Loc.DeleteButton,
            CloseButtonText = _vm.Loc.Get("CancelButton"),
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            GalleryService.DeletePhoto(photo.FilePath);
            CloseLightbox();
            LoadPhotos();
            _vm.ShowStatus(isZh ? "已删除照片" : "Photo deleted", "Success");
        }
        catch (Exception ex)
        {
            _vm.ShowStatus(ex.Message, "Error");
        }
    }

    private void ImportPhotos_Click(object sender, RoutedEventArgs e)
    {
        var res = GalleryService.ImportFromSiblingDirectories(_vm.Config.Paths.DataDir);
        LoadPhotos();
        var isZh = _vm.Loc.IsChinese;
        var msg = res.CopiedCount > 0
            ? (isZh ? $"已导入 {res.CopiedCount} 张照片（跳过 {res.SkippedCount} 张已存在）" : $"Imported {res.CopiedCount} photos ({res.SkippedCount} skipped)")
            : (isZh ? "未发现可导入的新照片" : "No new photos found to import");
        _vm.ShowStatus(msg, res.CopiedCount > 0 ? "Success" : "Info");
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = GalleryService.GetScreenshotsDirectory(_vm.Config.Paths.DataDir);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        MainViewModel.OpenDirectoryInExplorer(dir);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadPhotos();
}
