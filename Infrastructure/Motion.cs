using System.Runtime.InteropServices;

namespace HonorMagicBookHelper;

/// <summary>
/// How the panel and the notification cards move: one curve per direction and the time each
/// one runs for.
///
/// The shapes follow Windows' flyout motion - decelerate on the way in, accelerate on the
/// way out - so the panel reads as part of the shell; the exact control points differ where
/// the shell's own ones jump on a tall window (see each curve). Changing how it feels means
/// changing these numbers, not the code that applies them.
/// </summary>
internal static class Motion
{
    /// <summary>
    /// Entrance: fast at first, then it settles. Ease-out cubic, 1 - (1 - t)^3, written as the
    /// bezier that is exactly that polynomial. Not Windows' flyout curve (0, 0, 0, 1): that one
    /// starts with a vertical tangent, so on a 120 Hz screen the first frame alone covered a
    /// quarter of a 1552-pixel slide and the panel appeared to jump out before it decelerated.
    /// This one starts at three times the average speed - about a tenth of the distance per
    /// frame - and still arrives decelerating.
    /// </summary>
    internal const int SlideInMilliseconds = 250;

    internal static readonly CubicBezier SlideIn = new(1d / 3, 1, 2d / 3, 1);

    /// <summary>
    /// Exit: slower at first, then it leaves accelerating away instead of settling.
    /// Not Fluent's accelerate curve: that one ends almost vertical, so the last frame carries
    /// whatever is left of the panel off the screen in one step.
    /// </summary>
    internal const int SlideOutMilliseconds = 200;

    internal static readonly CubicBezier SlideOut = new(0.42, 0, 1, 1);

    /// <summary>
    /// How the shell's own hardware flyout, the volume and brightness pill above the taskbar,
    /// comes into view on Windows 11. Recorded frame by frame at 120 Hz: the pill starts out of
    /// sight below the working area, rises by its own height and does not fade at all - its fill
    /// has the same opacity in the first frame as in the last. Strong ease-out curve
    /// cubic-bezier(0, 0, 0, 1).
    /// </summary>
    internal const int RiseMilliseconds = 345;

    internal static readonly CubicBezier Rise = new(0, 0, 0, 1);

    /// <summary>
    /// How the same flyout leaves: back behind the taskbar, accelerating all the way, again
    /// without fading.
    /// </summary>
    internal const int DropMilliseconds = 150;

    internal static readonly CubicBezier Drop = new(0.55, 0, 1, 0.45);

    /// <summary>
    /// A frame later than this distorts the curve. Twenty milliseconds is a little over one
    /// 60 Hz refresh, so a 60 Hz screen never triggers it by itself, while a batch of missed
    /// compositions on a 120 Hz one no longer lands as a single long step.
    /// </summary>
    internal const int LateFrameMilliseconds = 20;

    /// <summary>Wall-clock ceiling: a slide that keeps missing frames is put in place anyway.</summary>
    internal const int LimitMilliseconds = 600;

    /// <summary>
    /// Move both edges on the same ease-in/out curve. Only the small stretch below
    /// depends on the size of the indicator, so long jumps still read as a moving pill.
    /// </summary>
    internal const int NavIndicatorMilliseconds = 250;
    internal const int NavSelectionFadeMilliseconds = 160;
    private static readonly CubicBezier NavTravel = new(0.32, 0, 0.2, 1);

    // The UI thread may be busy refreshing the page before the first callback arrives.
    // Anchor the run there, then cap missed frames just like the panel slide.
    internal struct NavClock
    {
        private long? _origin;
        private long _last;
        private long _position;

        internal long Advance(long elapsed)
        {
            if (_origin is null)
            {
                _origin = _last = elapsed;
                return 0;
            }
            if (elapsed - _origin.Value >= LimitMilliseconds)
                return NavIndicatorMilliseconds;

            if (elapsed > _last)
            {
                _position += Math.Min(elapsed - _last, LateFrameMilliseconds);
                _last = elapsed;
            }
            return _position;
        }
    }

    internal readonly record struct NavPillSpan(float Top, float Bottom);

    internal static NavPillSpan ComputeNavPillSpan(
        float fromTop, float fromBottom, float toTop, float toBottom, double progress)
    {
        if (progress <= 0)
            return new NavPillSpan(fromTop, Math.Max(fromTop, fromBottom));
        if (progress >= 1)
            return new NavPillSpan(toTop, Math.Max(toTop, toBottom));

        var t = NavTravel.Ease(progress);
        var top = Lerp(fromTop, toTop, t);
        var bottom = Lerp(fromBottom, toBottom, t);

        // Leave room for the existing stretch when reversing mid-flight. Neither edge
        // may overshoot its endpoint, even if the target is inside the current span.
        var topDelta = toTop - fromTop;
        var bottomDelta = toBottom - fromBottom;
        var travel = topDelta * bottomDelta > 0
            ? Math.Min(Math.Abs(topDelta), Math.Abs(bottomDelta))
            : 0;
        var height = toBottom - toTop;
        var room = Math.Max(0d, height * 1.55d - Math.Max(height, fromBottom - fromTop));
        var extension = Math.Min(room, travel * 0.5d) * 2d * t * (1d - t);
        return new NavPillSpan((float)(top - extension), (float)(bottom + extension));
    }

    internal static Color LerpColor(Color from, Color to, double progress)
    {
        var t = Math.Clamp(progress, 0d, 1d);
        return Color.FromArgb(
            (int)Math.Round(Lerp(from.A, to.A, t)),
            (int)Math.Round(Lerp(from.R, to.R, t)),
            (int)Math.Round(Lerp(from.G, to.G, t)),
            (int)Math.Round(Lerp(from.B, to.B, t)));
    }

    private static double Lerp(double from, double to, double t) => from + (to - from) * t;

    private const uint SpiGetClientAreaAnimation = 0x1042;

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);

    /// <summary>
    /// Whether system UI animations are enabled. Combines WinForms' <c>SPI_GETUIEFFECTS</c>
    /// check with <c>SPI_GETCLIENTAREAANIMATION</c>, which Windows 11's Accessibility
    /// "Animation effects" setting can toggle independently of legacy UI effects.
    /// </summary>
    internal static bool AnimationsEnabled => SystemInformation.UIEffectsEnabled && ClientAreaAnimationsEnabled();

    private static bool ClientAreaAnimationsEnabled()
        => !SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var enabled, 0) || enabled;
}

/// <summary>
/// A CSS-style cubic-bezier timing function: <c>x</c> is the elapsed fraction of the time,
/// <c>y</c> the fraction of the distance covered. The four values are the control points CSS
/// would be given, so a curve can be compared with, or copied from, a web design tool.
/// </summary>
internal readonly record struct CubicBezier(double X1, double Y1, double X2, double Y2)
{
    internal double Ease(double progress)
    {
        if (progress <= 0)
            return 0;
        if (progress >= 1)
            return 1;

        // x(t) rises monotonically for the curves used here, so bisection finds the t that
        // belongs to this x. Newton converges faster, and this runs twice per frame at most.
        var low = 0d;
        var high = 1d;
        for (var step = 0; step < 20; step++)
        {
            var middle = (low + high) / 2;
            if (X(middle) < progress)
                low = middle;
            else
                high = middle;
        }

        return Y((low + high) / 2);
    }

    /// <summary>
    /// The point in time at which the curve has covered <paramref name="fraction"/> of the
    /// distance: the inverse of <see cref="Ease"/>. Only meaningful on a curve that rises
    /// monotonically, which is every curve in <see cref="Motion"/>.
    /// </summary>
    internal double TimeAt(double fraction)
    {
        if (fraction <= 0)
            return 0;
        if (fraction >= 1)
            return 1;

        var low = 0d;
        var high = 1d;
        for (var step = 0; step < 20; step++)
        {
            var middle = (low + high) / 2;
            if (Ease(middle) < fraction)
                low = middle;
            else
                high = middle;
        }

        return (low + high) / 2;
    }

    private double X(double t) => 3 * (1 - t) * (1 - t) * t * X1 + 3 * (1 - t) * t * t * X2 + t * t * t;

    private double Y(double t) => 3 * (1 - t) * (1 - t) * t * Y1 + 3 * (1 - t) * t * t * Y2 + t * t * t;
}
