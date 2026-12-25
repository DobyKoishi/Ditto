using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace Ditto.App.Controls;

/// <summary>
/// Pure vector looping running-rabbit outline animation expanded from the Ditto icon silhouette.
/// Zero facial features, 60fps via CompositionTarget.Rendering, supports smooth morph to white mark.
/// </summary>
public sealed partial class RunningRabbitLoader : UserControl
{
    private static readonly Color Crimson = Color.FromArgb(0xFF, 0xC8, 0x1E, 0x2B);

    private bool _running;
    private bool _frozen;
    private TimeSpan _startTime = TimeSpan.Zero;
    private bool _hasStart;

    // Remember exact running state at the moment TransitionToMark starts so morphing has zero snap.
    private bool _morphActive;
    private double _snapTuck;
    private double _snapBounceY;
    private double _snapTilt;
    private double _snapEar;

    private static readonly double[] BodyExtend =
    [
        21, 56, 28, 39, 49, 36, 64, 41,
        70, 34, 80, 34, 87, 41,
        89, 44, 86, 48, 80, 49,
        74, 50, 72, 53, 75, 57,
        81, 63, 86, 68, 85, 73,
        84, 76, 79, 75, 76, 70,
        72, 64, 67, 60, 61, 60,
        50, 62, 41, 62, 34, 61,
        27, 68, 19, 74, 11, 75,
        7, 75, 7, 70, 12, 68,
        18, 65, 21, 61, 21, 56
    ];

    private static readonly double[] BodyTuck =
    [
        25, 59, 31, 35, 48, 31, 62, 40,
        68, 33, 78, 34, 84, 41,
        86, 44, 83, 48, 77, 49,
        71, 50, 68, 54, 66, 60,
        62, 66, 56, 71, 51, 72,
        47, 72, 46, 67, 51, 64,
        55, 62, 57, 60, 54, 59,
        46, 58, 39, 58, 34, 61,
        36, 68, 41, 74, 46, 75,
        49, 76, 46, 80, 40, 78,
        33, 75, 26, 67, 25, 59
    ];

    private static readonly double[] EarPts =
    [
        67, 38, 59, 25, 47, 17, 37, 19,
        33, 20, 35, 25, 43, 29,
        51, 33, 59, 37, 64, 41
    ];

    private static readonly double[] TailPts =
    [
        21, 56, 14, 55, 10, 49, 13, 44,
        16, 40, 22, 43, 23, 50
    ];

    public RunningRabbitLoader()
    {
        InitializeComponent();
        ApplyPose(0.0);

        Loaded += (_, _) => UpdateAnimationState();
        Unloaded += (_, _) => Stop();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateAnimationState());
    }

    public void ResetToCrimsonRunner()
    {
        _morphActive = false;
        _frozen = false;
        SetStrokeColor(Crimson);
        if (IsLoaded && Visibility == Visibility.Visible) Start();
    }

    /// <summary>
    /// Smoothly morphs the live running pose and crimson stroke into the static white mark
    /// over progress in [0, 1] with cubic ease-out (zero abrupt frame snap).
    /// </summary>
    public void TransitionToMark(double progress)
    {
        if (!_morphActive)
        {
            _morphActive = true;
            _frozen = true;
            Stop();
        }

        var p = Math.Clamp(progress, 0.0, 1.0);
        var ease = 1.0 - Math.Pow(1.0 - p, 3.0);

        var tuck = _snapTuck * (1.0 - ease);
        BodyPath.Data = BuildBezierPath(BodyExtend, BodyTuck, tuck);
        EarPath.Data = BuildStaticBezierPath(EarPts);
        TailPath.Data = BuildStaticBezierPath(TailPts);
        BodyBounce.Y = _snapBounceY * (1.0 - ease);
        BodyTilt.Angle = _snapTilt * (1.0 - ease);
        EarSwing.Angle = _snapEar * (1.0 - ease);

        var r = (byte)Math.Round(Crimson.R + (255 - Crimson.R) * ease);
        var g = (byte)Math.Round(Crimson.G + (255 - Crimson.G) * ease);
        var b = (byte)Math.Round(Crimson.B + (255 - Crimson.B) * ease);
        SetStrokeColor(Color.FromArgb(0xFF, r, g, b));
    }

    private void SetStrokeColor(Color c)
    {
        var brush = new SolidColorBrush(c);
        BodyPath.Stroke = brush;
        EarPath.Stroke = brush;
        TailPath.Stroke = brush;
    }

    public void Start()
    {
        if (_running || _frozen) return;
        _running = true;
        _hasStart = false;
        CompositionTarget.Rendering += OnRendering;
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void UpdateAnimationState()
    {
        if (IsLoaded && Visibility == Visibility.Visible && !_frozen)
        {
            Start();
        }
        else
        {
            Stop();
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

        var elapsed = (rea.RenderingTime - _startTime).TotalSeconds;
        ApplyPose(elapsed);
    }

    private void ApplyPose(double t)
    {
        var phase = (t / 0.72) * Math.PI * 2.0;
        var tuckBlend = 0.5 - 0.5 * Math.Cos(phase);
        var lift = Math.Sin(phase - 0.45);

        _snapTuck = tuckBlend;
        _snapBounceY = -lift * 5.2 - 1.5;
        _snapTilt = Math.Cos(phase - 0.3) * 5.5 - 1.5;
        _snapEar = Math.Sin(phase - 0.8) * 11.0;

        BodyPath.Data = BuildBezierPath(BodyExtend, BodyTuck, tuckBlend);
        EarPath.Data = BuildStaticBezierPath(EarPts);
        TailPath.Data = BuildStaticBezierPath(TailPts);

        BodyBounce.Y = _snapBounceY;
        BodyTilt.Angle = _snapTilt;
        EarSwing.Angle = _snapEar;
    }

    private static PathGeometry BuildBezierPath(double[] a, double[] b, double blend)
    {
        static Point Lerp(double[] p, double[] q, int idx, double w) =>
            new(p[idx] + (q[idx] - p[idx]) * w, p[idx + 1] + (q[idx + 1] - p[idx + 1]) * w);

        var fig = new PathFigure
        {
            StartPoint = Lerp(a, b, 0, blend),
            IsClosed = false,
            IsFilled = false
        };

        for (var i = 2; i < a.Length; i += 6)
        {
            fig.Segments.Add(new BezierSegment
            {
                Point1 = Lerp(a, b, i, blend),
                Point2 = Lerp(a, b, i + 2, blend),
                Point3 = Lerp(a, b, i + 4, blend)
            });
        }

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        return geo;
    }

    private static PathGeometry BuildStaticBezierPath(double[] pts)
    {
        var fig = new PathFigure
        {
            StartPoint = new Point(pts[0], pts[1]),
            IsClosed = false,
            IsFilled = false
        };

        for (var i = 2; i < pts.Length; i += 6)
        {
            fig.Segments.Add(new BezierSegment
            {
                Point1 = new Point(pts[i], pts[i + 1]),
                Point2 = new Point(pts[i + 2], pts[i + 3]),
                Point3 = new Point(pts[i + 4], pts[i + 5])
            });
        }

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        return geo;
    }
}
