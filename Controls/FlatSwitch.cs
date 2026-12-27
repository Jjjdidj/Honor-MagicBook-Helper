using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace HonorMagicBookHelper;

/// <summary>
/// An on/off switch. The settings it replaces were check boxes, and a square with a tick
/// reads as "one more option to tick" rather than "this feature is on" - with five of them
/// on four pages the window looked like a form instead of a control panel.
///
/// The row is laid out as icon, name, switch: the name is read from the left like every
/// other row of a card, and the state is read from the right, so a column of switches
/// lines up instead of starting wherever each label happens to end.
///
/// It stays a real CheckBox: Checked, CheckedChanged, Tab, space and the screen reader
/// behave exactly as before, so no page logic changes - only the drawing is replaced.
/// </summary>
internal sealed class FlatSwitch : CheckBox
{
    private const int AnimationDurationMilliseconds = 100;
    private const int AnimationIntervalMilliseconds = 15;

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = AnimationIntervalMilliseconds };
    private bool _hovered;
    private float _position;
    private float _fromPosition;
    private float _targetPosition;
    private long _startTimestamp;

    internal FlatSwitch()
    {
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,
            true);
        AutoSize = false;
        BackColor = AppTheme.Card;
        ForeColor = AppTheme.Foreground;
        Font = AppTheme.BaseFont;
        Cursor = Cursors.Hand;
        _timer.Tick += OnAnimationTick;
    }

    /// <summary>
    /// Icon in front of the name. It takes the accent colour while the switch is on, so
    /// the row can be read at a glance without looking for the track.
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal PanelIcon? Icon { get; set; }


    private int TrackWidth => Metrics.Scale(this, Metrics.SwitchTrackWidth);
    private int TrackHeight => Metrics.Scale(this, Metrics.SwitchTrackHeight);
    private int KnobSize => Metrics.Scale(this, Metrics.SwitchKnobSize);
    private int IconSize => Metrics.Scale(this, Metrics.IconInline);
    private int Gap => Metrics.Scale(this, Metrics.Space8);
    private int ContentLeft => Icon is null ? 0 : IconSize + Gap;

    public override Size GetPreferredSize(Size proposedSize) => new(
        ContentLeft + TextRenderer.MeasureText(Text, Font).Width + Gap + TrackWidth,
        Math.Max(Font.Height + Metrics.Scale(this, Metrics.Space6), TrackHeight + Metrics.Scale(this, Metrics.Space4)));

    protected override void OnMouseEnter(EventArgs eventArgs)
    {
        _hovered = true;
        Invalidate();
        base.OnMouseEnter(eventArgs);
    }

    protected override void OnMouseLeave(EventArgs eventArgs)
    {
        _hovered = false;
        Invalidate();
        base.OnMouseLeave(eventArgs);
    }

    protected override void OnCheckedChanged(EventArgs eventArgs)
    {
        var target = Checked ? 1f : 0f;
        if (!IsHandleCreated || !Visible || !Motion.AnimationsEnabled)
        {
            _timer.Stop();
            _position = target;
            _targetPosition = target;
            Invalidate();
        }
        else if (MathF.Abs(_position - target) > 0.001f)
        {
            _fromPosition = _position;
            _targetPosition = target;
            _startTimestamp = Stopwatch.GetTimestamp();
            _timer.Stop();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _position = target;
            _targetPosition = target;
            Invalidate();
        }
        base.OnCheckedChanged(eventArgs);
    }

    protected override void OnVisibleChanged(EventArgs eventArgs)
    {
        base.OnVisibleChanged(eventArgs);
        if (!Visible)
        {
            _timer.Stop();
            _position = Checked ? 1f : 0f;
            _targetPosition = _position;
        }
    }

    protected override void OnEnabledChanged(EventArgs eventArgs)
    {
        Invalidate();
        base.OnEnabledChanged(eventArgs);
    }

    private void OnAnimationTick(object? sender, EventArgs eventArgs)
    {
        var elapsed = (Stopwatch.GetTimestamp() - _startTimestamp) * 1000f / Stopwatch.Frequency;
        var progress = Math.Clamp(elapsed / AnimationDurationMilliseconds, 0f, 1f);
        var eased = 1f - MathF.Pow(1f - progress, 3f);
        _position = _fromPosition + (_targetPosition - _fromPosition) * eased;
        Invalidate();
        if (progress < 1f)
            return;

        _timer.Stop();
        _position = _targetPosition;
    }

    /// <summary>
    /// Resolves high-contrast track fill, border, and knob colours so the enabled-off state
    /// stays clearly legible in both dark and light themes (matching native Windows 11 toggles).
    /// </summary>
    internal static (Color TrackFill, Color TrackBorder, Color Knob) ResolveColors(
        bool enabled, float position, bool hovered, bool isDark,
        Color card, Color surface, Color background, Color separator, Color muted, Color accent)
    {
        if (!enabled)
            return (separator, separator, muted);

        var offFill = hovered ? surface : card;
        var offBorder = muted;
        var onKnob = isDark ? background : Color.White;

        if (position <= 0f)
            return (offFill, offBorder, muted);
        if (position >= 1f)
            return (accent, accent, onKnob);

        return (
            FlatPaint.Interpolate(offFill, accent, position),
            FlatPaint.Interpolate(offBorder, accent, position),
            FlatPaint.Interpolate(muted, onKnob, position));
    }

    protected override void OnPaint(PaintEventArgs paint)
    {
        var graphics = paint.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(BackColor);

        var top = Math.Max(0, (Height - TrackHeight) / 2);
        var track = new Rectangle(Math.Max(0, Width - TrackWidth), top, TrackWidth, TrackHeight);
        var position = _timer.Enabled ? _position : Checked ? 1f : 0f;

        var (trackColor, borderColor, knobColor) = ResolveColors(
            Enabled, position, _hovered, AppTheme.IsDark,
            AppTheme.Card, AppTheme.Surface, AppTheme.Background,
            AppTheme.Separator, AppTheme.Muted, AppTheme.Accent);

        var radius = TrackHeight / 2;
        using (var path = FlatPaint.RoundedRect(track, radius))
        using (var fill = new SolidBrush(trackColor))
            graphics.FillPath(fill, path);

        if (borderColor != trackColor)
        {
            using var path = FlatPaint.RoundedRect(
                new Rectangle(track.X, track.Y, Math.Max(0, track.Width - 1), Math.Max(0, track.Height - 1)),
                radius);
            using var border = new Pen(borderColor, FlatPaint.StrokeWidth(this));
            graphics.DrawPath(border, path);
        }

        var inset = Math.Max(1, (TrackHeight - KnobSize) / 2);
        var minKnobLeft = track.Left + inset;
        var maxKnobLeft = track.Right - inset - KnobSize;
        var knobLeft = minKnobLeft + (int)Math.Round((maxKnobLeft - minKnobLeft) * position);
        using (var knob = new SolidBrush(knobColor))
            graphics.FillEllipse(knob, knobLeft, top + inset, KnobSize, KnobSize);

        if (Icon is { } icon)
        {
            var iconColor = !Enabled
                ? AppTheme.Muted
                : position <= 0f
                    ? AppTheme.Muted
                    : position >= 1f
                        ? AppTheme.Accent
                        : FlatPaint.Interpolate(AppTheme.Muted, AppTheme.Accent, position);
            PanelIcons.Draw(
                graphics,
                icon,
                new Rectangle(0, (Height - IconSize) / 2, IconSize, IconSize),
                iconColor);
        }

        var textLeft = ContentLeft;
        TextRenderer.DrawText(
            graphics,
            Text,
            Font,
            new Rectangle(textLeft, 0, Math.Max(0, track.Left - Gap - textLeft), Height),
            Enabled ? ForeColor : AppTheme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis
                | TextFormatFlags.NoPrefix);

        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(graphics, track, ForeColor, BackColor);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Tick -= OnAnimationTick;
            _timer.Stop();
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
