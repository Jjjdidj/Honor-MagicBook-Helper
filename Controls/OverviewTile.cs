using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace HonorMagicBookHelper;

/// <summary>
/// One tile of the overview. A plain panel with a hand cursor was enough for the mouse, but
/// the tiles are the only way into four of the pages and could not be reached with Tab at
/// all. The tile stays the same panel; it only becomes focusable, answers Enter and Space,
/// and draws a focus frame so the keyboard has something to show.
/// </summary>
internal sealed class OverviewTile : Panel
{
    /// <summary>What a click on the tile does; the keyboard path calls the same action.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action? Activate { get; set; }

    /// <summary>Optional pre-handler returning true when the key was consumed (e.g. edit-mode menu or arrow navigation).</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<KeyEventArgs, bool>? KeyCommand { get; set; }

    private bool _dropTarget;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool DropTarget
    {
        get => _dropTarget;
        set
        {
            if (_dropTarget == value)
                return;
            _dropTarget = value;
            Invalidate();
        }
    }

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
        base.OnPaint(eventArgs);
        if (Width < 6 || Height < 6)
            return;

        if (_dropTarget)
        {
            // Draw top and bottom accent bars rather than a 4-sided outline: child labels and
            // col-0 icons sit flush with the side edges, whereas top/bottom padding is always clear.
            var stroke = Math.Max(2, FlatPaint.StrokeWidth(this) + 1);
            using var brush = new SolidBrush(AppTheme.Accent);
            eventArgs.Graphics.FillRectangle(brush, 0, 0, Width, stroke);
            eventArgs.Graphics.FillRectangle(brush, 0, Math.Max(0, Height - stroke), Width, stroke);
            return;
        }

        if (Focused)
        {
            using var pen = new Pen(AppTheme.Accent)
            {
                DashStyle = DashStyle.Dot
            };
            eventArgs.Graphics.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
        }
    }
}