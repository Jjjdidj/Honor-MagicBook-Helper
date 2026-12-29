using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace HonorMagicBookHelper;

/// <summary>
/// One tile of the overview. A plain panel with a hand cursor was enough for the mouse, but
/// the tiles are the only way into four of the pages and could not be reached with Tab at
/// all. The tile stays the same panel; it only becomes focusable, answers Enter and Space,
/// and draws a focus frame so the keyboard has something to show.
/// </summary>
internal enum TileDropEdge
{
    None,
    Left,
    Right
}

internal sealed class OverviewTile : Panel
{
    /// <summary>What a click on the tile does; the keyboard path calls the same action.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action? Activate { get; set; }

    /// <summary>Optional pre-handler returning true when the key was consumed (e.g. edit-mode menu or arrow navigation).</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<KeyEventArgs, bool>? KeyCommand { get; set; }

    private TileDropEdge _dropEdge;
    private bool _justDropped;
    private Color _surfaceFill = AppTheme.TileSurface;
    private Color _borderColor = AppTheme.TileBorder;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color SurfaceFill
    {
        get => _surfaceFill;
        set
        {
            if (_surfaceFill == value)
                return;
            _surfaceFill = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color BorderColor
    {
        get => _borderColor;
        set
        {
            if (_borderColor == value)
                return;
            _borderColor = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal TileDropEdge DropEdge
    {
        get => _dropEdge;
        set
        {
            if (_dropEdge == value)
                return;
            _dropEdge = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool JustDropped
    {
        get => _justDropped;
        set
        {
            if (_justDropped == value)
                return;
            _justDropped = value;
            Invalidate();
        }
    }

    internal bool DropTarget => _dropEdge != TileDropEdge.None;

    internal OverviewTile()
    {
        SetStyle(
            ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,
            true);
        TabStop = true;
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.PushButton;
    }

    private bool _spaceHeld;

    protected override bool IsInputKey(Keys keyData)
        => keyData is Keys.Enter or Keys.Space or Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Delete
            || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs eventArgs)
    {
        if (KeyCommand is { } handler && handler(eventArgs))
        {
            eventArgs.Handled = true;
            eventArgs.SuppressKeyPress = true;
            return;
        }

        if (eventArgs.KeyCode == Keys.Enter)
        {
            eventArgs.Handled = true;
            Activate?.Invoke();
            return;
        }

        if (eventArgs.KeyCode == Keys.Space)
        {
            eventArgs.Handled = true;
            _spaceHeld = true;
            return;
        }

        base.OnKeyDown(eventArgs);
    }

    protected override void OnKeyUp(KeyEventArgs eventArgs)
    {
        if (eventArgs.KeyCode == Keys.Space)
        {
            eventArgs.Handled = true;
            var armed = _spaceHeld;
            _spaceHeld = false;
            if (armed)
                Activate?.Invoke();
            return;
        }

        base.OnKeyUp(eventArgs);
    }

    protected override void OnGotFocus(EventArgs eventArgs)
    {
        base.OnGotFocus(eventArgs);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs eventArgs)
    {
        _spaceHeld = false;
        base.OnLostFocus(eventArgs);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs eventArgs)
    {
        var graphics = eventArgs.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(FlatPaint.BackdropColor(this));

        if (Width < 6 || Height < 6)
            return;

        var radius = Metrics.Scale(this, Metrics.TileRadius);
        var borderWidth = FlatPaint.StrokeWidth(this);
        FlatPaint.FillAndDrawBorder(graphics, Size, radius, _surfaceFill, _borderColor, borderWidth);

        if (_dropEdge != TileDropEdge.None)
        {
            // Draw a vertical insertion line on the target edge so users see whether the
            // dragged tile lands before or after the hovered tile.
            var stroke = Math.Max(2, borderWidth + 1);
            var pad = Metrics.Scale(this, Metrics.TileRadius);
            var lineHeight = Math.Max(4, Height - pad * 2);
            var x = _dropEdge == TileDropEdge.Left ? 0 : Math.Max(0, Width - stroke);
            using var brush = new SolidBrush(AppTheme.Accent);
            using var path = FlatPaint.RoundedRect(new RectangleF(x, pad, stroke, lineHeight), stroke / 2F);
            graphics.FillPath(brush, path);
            return;
        }

        if (_justDropped)
        {
            var stroke = Math.Max(2, borderWidth);
            var pad = Metrics.Scale(this, Metrics.TileRadius);
            var barWidth = Math.Max(4, Width - pad * 2);
            using var brush = new SolidBrush(AppTheme.Accent);
            using var path = FlatPaint.RoundedRect(
                new RectangleF(pad, Math.Max(0, Height - stroke - borderWidth), barWidth, stroke),
                stroke / 2F);
            graphics.FillPath(brush, path);
            return;
        }

        if (Focused && ShowFocusCues)
        {
            var inset = Metrics.Scale(this, Metrics.FocusInset);
            var previousOffset = graphics.PixelOffsetMode;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            try
            {
                using var path = FlatPaint.RoundedRect(
                    new RectangleF(
                        inset + borderWidth / 2F,
                        inset + borderWidth / 2F,
                        Math.Max(1F, Width - inset * 2 - borderWidth),
                        Math.Max(1F, Height - inset * 2 - borderWidth)),
                    Math.Max(0F, radius - inset));
                using var pen = new Pen(AppTheme.Accent, borderWidth)
                {
                    DashStyle = DashStyle.Dot
                };
                graphics.DrawPath(pen, path);
            }
            finally
            {
                graphics.PixelOffsetMode = previousOffset;
            }
        }
    }
}