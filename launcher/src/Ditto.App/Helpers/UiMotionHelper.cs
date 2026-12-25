using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace Ditto.App.Helpers;

/// <summary>
/// Lightweight WinUI 3 motion helpers that automatically respect Windows "Animation effects".
/// </summary>
public static class UiMotionHelper
{
    private static readonly UISettings UiSettings = new();

    public static bool AnimationsEnabled => UiSettings.AnimationsEnabled;

    public static void StaggerEntrance(params UIElement[] elements)
    {
        if (!AnimationsEnabled || elements.Length == 0) return;

        var sb = new Storyboard();
        for (var i = 0; i < elements.Length; i++)
        {
            var el = elements[i];
            if (el.Visibility != Visibility.Visible) continue;

            if (el.RenderTransform is not TranslateTransform tt)
            {
                tt = new TranslateTransform();
                el.RenderTransform = tt;
            }

            el.Opacity = 0;
            tt.Y = 12;

            var begin = TimeSpan.FromMilliseconds(i * 32);
            var dur = new Duration(TimeSpan.FromMilliseconds(220));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            var fade = new DoubleAnimation
            {
                From = 0,
                To = 1,
                BeginTime = begin,
                Duration = dur,
                EasingFunction = ease
            };
            Storyboard.SetTarget(fade, el);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var slide = new DoubleAnimation
            {
                From = 12,
                To = 0,
                BeginTime = begin,
                Duration = dur,
                EasingFunction = ease
            };
            Storyboard.SetTarget(slide, tt);
            Storyboard.SetTargetProperty(slide, "Y");

            sb.Children.Add(fade);
            sb.Children.Add(slide);
        }

        if (sb.Children.Count > 0) sb.Begin();
    }

    public static void AnimateWidth(FrameworkElement target, double toWidth, int durationMs = 260)
    {
        var clamped = Math.Max(0, Math.Round(toWidth, 1));
        if (!AnimationsEnabled || Math.Abs(target.Width - clamped) < 0.5 || double.IsNaN(target.Width))
        {
            target.Width = clamped;
            return;
        }

        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = target.Width,
            To = clamped,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Width");
        sb.Children.Add(anim);
        sb.Begin();
    }

    public static void FadeSlideIn(UIElement target, double fromY = 10, int durationMs = 200)
    {
        if (!AnimationsEnabled)
        {
            target.Opacity = 1;
            if (target.RenderTransform is TranslateTransform t0) t0.Y = 0;
            return;
        }

        if (target.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            target.RenderTransform = tt;
        }

        target.Opacity = 0;
        tt.Y = fromY;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(durationMs));
        var sb = new Storyboard();

        var fade = new DoubleAnimation { From = 0, To = 1, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(fade, target);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slide = new DoubleAnimation { From = fromY, To = 0, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(slide, tt);
        Storyboard.SetTargetProperty(slide, "Y");

        sb.Children.Add(fade);
        sb.Children.Add(slide);
        sb.Begin();
    }
}
