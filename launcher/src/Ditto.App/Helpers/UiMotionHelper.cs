using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    public static void AnimateIndicator(FrameworkElement indicator, double toX, double toWidth, bool animate = true, int durationMs = 220)
    {
        var x = Math.Round(toX, 1);
        var w = Math.Max(0, Math.Round(toWidth, 1));
        if (indicator.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            indicator.RenderTransform = tt;
        }

        if (!animate || !AnimationsEnabled || indicator.Visibility != Visibility.Visible || double.IsNaN(indicator.Width) || indicator.Width <= 0)
        {
            tt.X = x;
            indicator.Width = w;
            indicator.Visibility = Visibility.Visible;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(durationMs));
        var sb = new Storyboard();

        var animX = new DoubleAnimation { From = tt.X, To = x, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(animX, tt);
        Storyboard.SetTargetProperty(animX, "X");

        var animW = new DoubleAnimation
        {
            From = indicator.Width,
            To = w,
            Duration = dur,
            EasingFunction = ease,
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(animW, indicator);
        Storyboard.SetTargetProperty(animW, "Width");

        sb.Children.Add(animX);
        sb.Children.Add(animW);
        sb.Begin();
    }

    public static void ApplySlidingIndicator(Border indicator, FrameworkElement target, FrameworkElement container, bool animate = true, int durationMs = 220)
    {
        if (target.ActualWidth <= 0 || container.ActualWidth <= 0) return;
        try
        {
            var pt = target.TransformToVisual(container).TransformPoint(new Windows.Foundation.Point(0, 0));
            var baseX = indicator.RenderTransform is TranslateTransform tt ? tt.X : 0;
            // Subtract current indicator offset because TransformToVisual measures relative to container, not indicator.
            if (double.IsNaN(baseX)) baseX = 0;
            AnimateIndicator(indicator, pt.X, target.ActualWidth, animate, durationMs);
        }
        catch { }
    }

    public static void FadeSlideOut(UIElement target, double toY = 8, int durationMs = 150, Action? onCompleted = null)
    {
        if (!AnimationsEnabled)
        {
            target.Opacity = 0;
            onCompleted?.Invoke();
            return;
        }

        if (target.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            target.RenderTransform = tt;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var dur = new Duration(TimeSpan.FromMilliseconds(durationMs));
        var sb = new Storyboard();

        var fade = new DoubleAnimation { From = target.Opacity, To = 0, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(fade, target);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slide = new DoubleAnimation { From = tt.Y, To = toY, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(slide, tt);
        Storyboard.SetTargetProperty(slide, "Y");

        sb.Children.Add(fade);
        sb.Children.Add(slide);
        if (onCompleted is not null)
        {
            sb.Completed += (_, _) => onCompleted();
        }
        sb.Begin();
    }

    public static void FadeScaleOut(UIElement target, double toScale = 1.035, int durationMs = 300, Action? onCompleted = null)
    {
        if (!AnimationsEnabled)
        {
            target.Opacity = 0;
            onCompleted?.Invoke();
            return;
        }

        if (target is FrameworkElement fe)
        {
            fe.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        }

        if (target.RenderTransform is not ScaleTransform st)
        {
            st = new ScaleTransform { ScaleX = 1.0, ScaleY = 1.0 };
            target.RenderTransform = st;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(durationMs));
        var sb = new Storyboard();

        var fade = new DoubleAnimation { From = target.Opacity, To = 0, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(fade, target);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var sx = new DoubleAnimation { From = st.ScaleX, To = toScale, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(sx, st);
        Storyboard.SetTargetProperty(sx, "ScaleX");

        var sy = new DoubleAnimation { From = st.ScaleY, To = toScale, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(sy, st);
        Storyboard.SetTargetProperty(sy, "ScaleY");

        sb.Children.Add(fade);
        sb.Children.Add(sx);
        sb.Children.Add(sy);
        if (onCompleted is not null)
        {
            sb.Completed += (_, _) => onCompleted();
        }
        sb.Begin();
    }

    public static void CrossfadePair(UIElement incoming, UIElement outgoing, double slideFromX, int durationMs = 190, Action? onCompleted = null)
    {
        if (!AnimationsEnabled)
        {
            incoming.Opacity = 1;
            outgoing.Opacity = 0;
            onCompleted?.Invoke();
            return;
        }

        if (incoming.RenderTransform is not TranslateTransform inT)
        {
            inT = new TranslateTransform();
            incoming.RenderTransform = inT;
        }
        if (outgoing.RenderTransform is not TranslateTransform outT)
        {
            outT = new TranslateTransform();
            outgoing.RenderTransform = outT;
        }

        incoming.Opacity = 0;
        inT.X = slideFromX;
        inT.Y = 0;
        outT.Y = 0;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(durationMs));
        var sb = new Storyboard();

        var inFade = new DoubleAnimation { From = 0, To = 1, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(inFade, incoming);
        Storyboard.SetTargetProperty(inFade, "Opacity");

        var inSlide = new DoubleAnimation { From = slideFromX, To = 0, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(inSlide, inT);
        Storyboard.SetTargetProperty(inSlide, "X");

        var outFade = new DoubleAnimation { From = outgoing.Opacity, To = 0, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(outFade, outgoing);
        Storyboard.SetTargetProperty(outFade, "Opacity");

        var outSlide = new DoubleAnimation { From = 0, To = -slideFromX * 0.45, Duration = dur, EasingFunction = ease };
        Storyboard.SetTarget(outSlide, outT);
        Storyboard.SetTargetProperty(outSlide, "X");

        sb.Children.Add(inFade);
        sb.Children.Add(inSlide);
        sb.Children.Add(outFade);
        sb.Children.Add(outSlide);
        if (onCompleted is not null)
        {
            sb.Completed += (_, _) => onCompleted();
        }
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
