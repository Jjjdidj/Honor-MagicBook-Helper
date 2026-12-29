using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace HonorMagicBookHelper;

/// <summary>
/// The small graphic at the bottom of an overview tile. A number alone says what the
/// value is; the meter says where it sits on the scale the setting belongs to, which is
/// the part that needs a second look when it is written as text.
///
/// Two shapes, because the settings are not all the same kind of scale:
/// <see cref="MeterKind.Segments"/> for a choice between a few levels (backlight,
/// performance mode, the refresh-rate pair) and <see cref="MeterKind.Range"/> for a
/// position on a 0–100 axis (the charge range and the current charge).
///
/// Read-only: the tile sets the values, there are no clicks here.
/// </summary>
internal sealed class TileMeter : Control
{
    internal enum MeterKind
    {
        Segments,
        Levels,
        Dots,
        Range
    }

    private MeterKind _kind;
    private Tone _tone = Tone.Accent;
    private int _segments = 2;
    private int? _selected;
    private int _bandStart;
    private int _bandEnd = 100;
    private int? _marker;

    internal TileMeter(MeterKind kind)
    {
        _kind = kind;
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,
            true);
        BackColor = AppTheme.TileSurface;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal MeterKind Kind
    {
        get => _kind;
        set
        {
            if (_kind == value)
                return;
            _kind = value;
            Invalidate();
        }
    }

    /// <summary>Semantic colour of the live part; <see cref="Tone.Accent"/> by default.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Tone Tone
    {
        get => _tone;
        set
        {
            if (_tone == value)
                return;
            _tone = value;
            Invalidate();
        }
    }

    private int Thickness => Math.Max(2, Metrics.Scale(this, Metrics.TileMeterHeight));

    /// <summary>How many levels the scale has, and which one is live.</summary>
    internal void SetSegments(int count, int? selected)
    {
        count = Math.Clamp(count, 1, 6);
        selected = selected is { } index && index >= 0 && index < count ? index : null;
        if (count == _segments && selected == _selected)
            return;

        _segments = count;
        _selected = selected;
        Invalidate();
    }

    /// <summary>The allowed band on a 0–100 axis and the current position on it.</summary>
    internal void SetRange(int start, int end, int? marker)
    {
        start = Math.Clamp(start, 0, 100);
        end = Math.Clamp(end, 0, 100);
        if (end < start)
            (start, end) = (end, start);
        marker = marker is { } value ? Math.Clamp(value, 0, 100) : null;
        if (start == _bandStart && end == _bandEnd && marker == _marker)
            return;

        _bandStart = start;
        _bandEnd = end;
        _marker = marker;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs paint)
    {
        var graphics = paint.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(BackColor);

        var tint = Tone == Tone.Muted
            ? Color.FromArgb(AppTheme.IsDark ? 135 : 125, AppTheme.Muted)
            : AppTheme.ToneColor(Tone);
        var trackColor = AppTheme.TileTrack;
        var top = Math.Max(0, (Height - Thickness) / 2);
        var left = 0;
        var right = Math.Max(1, Width - 1);
        var radius = Thickness / 2F;

        if (_kind == MeterKind.Range)
        {
            using (var track = new SolidBrush(trackColor))
            using (var path = FlatPaint.RoundedRect(new RectangleF(left, top, right - left, Thickness), radius))
                graphics.FillPath(track, path);

            var startX = Position(_bandStart, left, right);
            var endX = Position(_bandEnd, left, right);
            using (var band = new SolidBrush(tint))
            using (var path = FlatPaint.RoundedRect(
                       new RectangleF(startX, top, Math.Max(Thickness, endX - startX), Thickness), radius))
                graphics.FillPath(band, path);

            if (_marker is { } marker)
            {
                // A rounded pill through the track with a thin halo matching the tile fill so
                // the live marker stays separated cleanly from bright accent bands.
                var markerX = Position(marker, left, right);
                var markerWidth = Math.Max(3F, Metrics.Scale(this, Metrics.TileMeterMarkerWidth) + 0.5F);
                var markerHeight = Math.Min(Height, Math.Max(Thickness + 2F, Metrics.Scale(this, Metrics.TileMeterMarkerHeight)));
                var markerLeft = Math.Clamp(markerX - markerWidth / 2F, 0F, Math.Max(0F, Width - markerWidth));
                var markerTop = (Height - markerHeight) / 2F;
                var halo = Math.Max(1F, Metrics.Scale(this, Metrics.Space1) * 1.4F);
                var haloRect = new RectangleF(
                    Math.Max(0F, markerLeft - halo),
                    Math.Max(0F, markerTop - halo),
                    Math.Min(Width, markerWidth + halo * 2F),
                    Math.Min(Height, markerHeight + halo * 2F));
                using (var haloBrush = new SolidBrush(BackColor))
                using (var haloPath = FlatPaint.RoundedRect(haloRect, haloRect.Width / 2F))
                    graphics.FillPath(haloBrush, haloPath);

                using var brush = new SolidBrush(AppTheme.Foreground);
                using var path = FlatPaint.RoundedRect(
                    new RectangleF(markerLeft, markerTop, markerWidth, markerHeight),
                    markerWidth / 2F);
                graphics.FillPath(brush, path);
            }

            return;
        }

        if (_kind == MeterKind.Levels)
        {
            var barWidth = Math.Max(4, Metrics.Scale(this, Metrics.TileLevelBarWidth));
            var barHeight = Math.Max(2, Metrics.Scale(this, Metrics.TileLevelBarHeight));
            var barGap = Math.Max(2, Metrics.Scale(this, Metrics.TileMeterSegmentGap));
            var barTop = Math.Max(0, (Height - barHeight) / 2F);
            var barRadius = barHeight / 2F;
            for (var index = 0; index < _segments; index++)
            {
                var x = left + index * (barWidth + barGap);
                var lit = _selected is { } selected && index <= selected;
                using var brush = new SolidBrush(lit ? tint : trackColor);
                using var path = FlatPaint.RoundedRect(new RectangleF(x, barTop, barWidth, barHeight), barRadius);
                graphics.FillPath(brush, path);
            }

            return;
        }

        if (_kind == MeterKind.Dots)
        {
            var dotSize = Math.Max(3, Metrics.Scale(this, Metrics.TileDotSize));
            var pillWidth = Math.Max(dotSize + 2, Metrics.Scale(this, Metrics.TileDotPillWidth));
            var dotGap = Math.Max(2, Metrics.Scale(this, Metrics.TileDotGap));
            var dotTop = Math.Max(0, (Height - dotSize) / 2F);
            var dotRadius = dotSize / 2F;
            float x = left;
            for (var index = 0; index < _segments; index++)
            {
                var live = _selected == index;
                var w = live ? pillWidth : dotSize;
                using var brush = new SolidBrush(live ? tint : trackColor);
                using var path = FlatPaint.RoundedRect(new RectangleF(x, dotTop, w, dotSize), dotRadius);
                graphics.FillPath(brush, path);
                x += w + dotGap;
            }

            return;
        }

        var gap = Math.Max(1, Metrics.Scale(this, Metrics.TileMeterSegmentGap));
        var width = (right - left - gap * (_segments - 1)) / (double)_segments;
        for (var index = 0; index < _segments; index++)
        {
            var x = left + (int)Math.Round(index * (width + gap));
            var segmentWidth = Math.Max(1, (int)Math.Round(width));
            var live = _selected == index;
            using var brush = new SolidBrush(live ? tint : trackColor);
            using var path = FlatPaint.RoundedRect(new RectangleF(x, top, segmentWidth, Thickness), radius);
            graphics.FillPath(brush, path);
        }
    }

    private static int Position(int percent, int left, int right)
        => left + (int)Math.Round((right - left) * (percent / 100.0));
}
