using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using ezmovie.Core.Models;

namespace ezmovie.Infrastructure.Capture;

internal sealed class RegionSelectionOverlayForm : Form
{
    private const int MinimumSelectionSize = 48;
    private const int HandleRadius = 8;
    private const int ToolbarInset = 12;

    private readonly Rectangle _virtualBounds;
    private readonly Bitmap _screenSnapshot;
    private readonly FloatingToolbarControl _toolbar;
    private Rectangle _selection;
    private DragMode _dragMode;
    private Point _dragAnchor;
    private Rectangle _dragOrigin;
    private bool _selectionConfirmed;

    public RegionSelectionOverlayForm()
    {
        _virtualBounds = SystemInformation.VirtualScreen;
        _screenSnapshot = new Bitmap(_virtualBounds.Width, _virtualBounds.Height);

        using (var graphics = Graphics.FromImage(_screenSnapshot))
        {
            graphics.CopyFromScreen(_virtualBounds.Location, Point.Empty, _virtualBounds.Size);
        }

        StartPosition = FormStartPosition.Manual;
        Bounds = _virtualBounds;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;

        _toolbar = new FloatingToolbarControl();
        _toolbar.CancelClicked += (_, _) => CancelSelection();
        _toolbar.ConfirmClicked += (_, _) => ConfirmSelection();
        Controls.Add(_toolbar);

        _selection = CreateDefaultSelection();
        LayoutToolbar();

        MouseDown += OnOverlayMouseDown;
        MouseMove += OnOverlayMouseMove;
        MouseUp += OnOverlayMouseUp;
        MouseDoubleClick += OnOverlayMouseDoubleClick;
        KeyDown += OnOverlayKeyDown;
    }

    public RectInt32 SelectedRegion =>
        new(
            _selection.X + _virtualBounds.X,
            _selection.Y + _virtualBounds.Y,
            _selection.Width,
            _selection.Height);

    public bool SelectionConfirmed => _selectionConfirmed;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _screenSnapshot.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImageUnscaled(_screenSnapshot, 0, 0);

        using var overlayBrush = new SolidBrush(Color.FromArgb(110, 0, 0, 0));
        var fullRect = new Rectangle(Point.Empty, ClientSize);
        using var outside = new Region(fullRect);
        outside.Exclude(_selection);
        e.Graphics.FillRegion(overlayBrush, outside);

        using var borderPen = new Pen(Color.White, 2)
        {
            DashStyle = DashStyle.Dash
        };
        e.Graphics.DrawRectangle(borderPen, _selection);

        DrawHandles(e.Graphics);
    }

    private void DrawHandles(Graphics graphics)
    {
        foreach (var handleCenter in GetHandleCenters(_selection))
        {
            var handleRect = new Rectangle(
                handleCenter.X - 3,
                handleCenter.Y - 3,
                6,
                6);

            graphics.FillEllipse(Brushes.White, handleRect);
        }
    }

    private Rectangle CreateDefaultSelection()
    {
        var width = Math.Min(720, (int)(_virtualBounds.Width * 0.5));
        var height = Math.Min(450, (int)(_virtualBounds.Height * 0.5));
        var x = (_virtualBounds.Width - width) / 2;
        var y = (_virtualBounds.Height - height) / 2;
        return NormalizeRect(new Rectangle(x, y, width, height));
    }

    private void OnOverlayMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }

        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        _dragMode = HitTestSelection(e.Location);
        _dragAnchor = e.Location;
        _dragOrigin = _selection;

        if (_dragMode == DragMode.None)
        {
            _dragMode = DragMode.Create;
            _selection = NormalizeRect(new Rectangle(e.Location, Size.Empty));
            _dragOrigin = _selection;
        }
    }

    private void OnOverlayMouseMove(object? sender, MouseEventArgs e)
    {
        if (_dragMode == DragMode.None)
        {
            Cursor = GetCursorForMode(HitTestSelection(e.Location));
            return;
        }

        _selection = _dragMode switch
        {
            DragMode.Move => MoveSelection(e.Location),
            DragMode.Create => NormalizeRect(new Rectangle(_dragAnchor, new Size(e.X - _dragAnchor.X, e.Y - _dragAnchor.Y))),
            _ => ResizeSelection(e.Location)
        };

        _selection = ClampToBounds(EnforceMinimumSize(_selection, _dragMode));
        LayoutToolbar();
        Invalidate();
    }

    private void OnOverlayMouseUp(object? sender, MouseEventArgs e)
    {
        _dragMode = DragMode.None;
    }

    private void OnOverlayMouseDoubleClick(object? sender, MouseEventArgs e)
    {
        if (_selection.Contains(e.Location))
        {
            ConfirmSelection();
        }
    }

    private void OnOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            CancelSelection();
            return;
        }

        if (e.KeyCode == Keys.Enter)
        {
            ConfirmSelection();
        }
    }

    private void LayoutToolbar()
    {
        var toolbarX = _selection.Right - _toolbar.Width - ToolbarInset;
        var toolbarY = _selection.Bottom - _toolbar.Height - ToolbarInset;

        toolbarX = Math.Clamp(toolbarX, 12, Math.Max(12, ClientSize.Width - _toolbar.Width - 12));
        toolbarY = Math.Clamp(toolbarY, 12, Math.Max(12, ClientSize.Height - _toolbar.Height - 12));

        _toolbar.Location = new Point(toolbarX, toolbarY);
        _toolbar.BringToFront();
    }

    private void ConfirmSelection()
    {
        _selectionConfirmed = true;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void CancelSelection()
    {
        _selectionConfirmed = false;
        DialogResult = DialogResult.Cancel;
        Close();
    }

    private Rectangle MoveSelection(Point currentPoint)
    {
        var deltaX = currentPoint.X - _dragAnchor.X;
        var deltaY = currentPoint.Y - _dragAnchor.Y;
        return new Rectangle(
            _dragOrigin.X + deltaX,
            _dragOrigin.Y + deltaY,
            _dragOrigin.Width,
            _dragOrigin.Height);
    }

    private Rectangle ResizeSelection(Point currentPoint)
    {
        var rect = _dragOrigin;

        if (_dragMode is DragMode.ResizeLeft or DragMode.ResizeTopLeft or DragMode.ResizeBottomLeft)
        {
            rect.X = currentPoint.X;
            rect.Width = _dragOrigin.Right - currentPoint.X;
        }

        if (_dragMode is DragMode.ResizeRight or DragMode.ResizeTopRight or DragMode.ResizeBottomRight)
        {
            rect.Width = currentPoint.X - _dragOrigin.Left;
        }

        if (_dragMode is DragMode.ResizeTop or DragMode.ResizeTopLeft or DragMode.ResizeTopRight)
        {
            rect.Y = currentPoint.Y;
            rect.Height = _dragOrigin.Bottom - currentPoint.Y;
        }

        if (_dragMode is DragMode.ResizeBottom or DragMode.ResizeBottomLeft or DragMode.ResizeBottomRight)
        {
            rect.Height = currentPoint.Y - _dragOrigin.Top;
        }

        return NormalizeRect(rect);
    }

    private static Rectangle NormalizeRect(Rectangle rect)
    {
        var left = Math.Min(rect.Left, rect.Right);
        var top = Math.Min(rect.Top, rect.Bottom);
        var right = Math.Max(rect.Left, rect.Right);
        var bottom = Math.Max(rect.Top, rect.Bottom);
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private Rectangle EnforceMinimumSize(Rectangle rect, DragMode dragMode)
    {
        var adjusted = rect;

        if (adjusted.Width < MinimumSelectionSize)
        {
            adjusted = dragMode is DragMode.ResizeLeft or DragMode.ResizeTopLeft or DragMode.ResizeBottomLeft
                ? Rectangle.FromLTRB(adjusted.Right - MinimumSelectionSize, adjusted.Top, adjusted.Right, adjusted.Bottom)
                : Rectangle.FromLTRB(adjusted.Left, adjusted.Top, adjusted.Left + MinimumSelectionSize, adjusted.Bottom);
        }

        if (adjusted.Height < MinimumSelectionSize)
        {
            adjusted = dragMode is DragMode.ResizeTop or DragMode.ResizeTopLeft or DragMode.ResizeTopRight
                ? Rectangle.FromLTRB(adjusted.Left, adjusted.Bottom - MinimumSelectionSize, adjusted.Right, adjusted.Bottom)
                : Rectangle.FromLTRB(adjusted.Left, adjusted.Top, adjusted.Right, adjusted.Top + MinimumSelectionSize);
        }

        return adjusted;
    }

    private Rectangle ClampToBounds(Rectangle rect)
    {
        var left = Math.Max(0, rect.Left);
        var top = Math.Max(0, rect.Top);
        var right = Math.Min(ClientSize.Width, rect.Right);
        var bottom = Math.Min(ClientSize.Height, rect.Bottom);

        if (right - left < MinimumSelectionSize)
        {
            right = Math.Min(ClientSize.Width, left + MinimumSelectionSize);
            left = Math.Max(0, right - MinimumSelectionSize);
        }

        if (bottom - top < MinimumSelectionSize)
        {
            bottom = Math.Min(ClientSize.Height, top + MinimumSelectionSize);
            top = Math.Max(0, bottom - MinimumSelectionSize);
        }

        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private DragMode HitTestSelection(Point point)
    {
        var handles = GetHandleCenters(_selection).ToArray();

        if (DistanceWithin(point, handles[0])) return DragMode.ResizeTopLeft;
        if (DistanceWithin(point, handles[1])) return DragMode.ResizeTop;
        if (DistanceWithin(point, handles[2])) return DragMode.ResizeTopRight;
        if (DistanceWithin(point, handles[3])) return DragMode.ResizeRight;
        if (DistanceWithin(point, handles[4])) return DragMode.ResizeBottomRight;
        if (DistanceWithin(point, handles[5])) return DragMode.ResizeBottom;
        if (DistanceWithin(point, handles[6])) return DragMode.ResizeBottomLeft;
        if (DistanceWithin(point, handles[7])) return DragMode.ResizeLeft;

        return _selection.Contains(point) ? DragMode.Move : DragMode.None;
    }

    private static IEnumerable<Point> GetHandleCenters(Rectangle rect)
    {
        yield return rect.Location;
        yield return new Point(rect.Left + rect.Width / 2, rect.Top);
        yield return new Point(rect.Right, rect.Top);
        yield return new Point(rect.Right, rect.Top + rect.Height / 2);
        yield return new Point(rect.Right, rect.Bottom);
        yield return new Point(rect.Left + rect.Width / 2, rect.Bottom);
        yield return new Point(rect.Left, rect.Bottom);
        yield return new Point(rect.Left, rect.Top + rect.Height / 2);
    }

    private static bool DistanceWithin(Point point, Point target) =>
        Math.Abs(point.X - target.X) <= HandleRadius && Math.Abs(point.Y - target.Y) <= HandleRadius;

    private static Cursor GetCursorForMode(DragMode mode) => mode switch
    {
        DragMode.Move => Cursors.SizeAll,
        DragMode.ResizeLeft or DragMode.ResizeRight => Cursors.SizeWE,
        DragMode.ResizeTop or DragMode.ResizeBottom => Cursors.SizeNS,
        DragMode.ResizeTopLeft or DragMode.ResizeBottomRight => Cursors.SizeNWSE,
        DragMode.ResizeTopRight or DragMode.ResizeBottomLeft => Cursors.SizeNESW,
        _ => Cursors.Cross
    };

    private enum DragMode
    {
        None,
        Create,
        Move,
        ResizeLeft,
        ResizeTop,
        ResizeRight,
        ResizeBottom,
        ResizeTopLeft,
        ResizeTopRight,
        ResizeBottomRight,
        ResizeBottomLeft
    }

    private sealed class FloatingToolbarControl : Control
    {
        private readonly Rectangle _cancelRect = new(10, 8, 30, 30);
        private readonly Rectangle _confirmRect = new(48, 8, 30, 30);
        private string? _hoveredAction;

        public FloatingToolbarControl()
        {
            Size = new Size(88, 46);
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.UserPaint |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Default;
        }

        public event EventHandler? CancelClicked;
        public event EventHandler? ConfirmClicked;

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            using var backgroundPath = CreateRoundedRectPath(new Rectangle(0, 0, Width - 1, Height - 1), 14);
            using var backgroundBrush = new SolidBrush(Color.FromArgb(150, 24, 24, 28));
            using var borderPen = new Pen(Color.FromArgb(90, 255, 255, 255));
            e.Graphics.FillPath(backgroundBrush, backgroundPath);
            e.Graphics.DrawPath(borderPen, backgroundPath);

            DrawActionCircle(e.Graphics, _cancelRect, _hoveredAction == "cancel");
            DrawActionCircle(e.Graphics, _confirmRect, _hoveredAction == "confirm");
            DrawCrossIcon(e.Graphics, _cancelRect, _hoveredAction == "cancel");
            DrawCheckIcon(e.Graphics, _confirmRect, _hoveredAction == "confirm");
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var hovered = _cancelRect.Contains(e.Location)
                ? "cancel"
                : _confirmRect.Contains(e.Location)
                    ? "confirm"
                    : null;

            if (_hoveredAction != hovered)
            {
                _hoveredAction = hovered;
                Invalidate();
            }

            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hoveredAction is not null)
            {
                _hoveredAction = null;
                Invalidate();
            }

            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (_cancelRect.Contains(e.Location))
                {
                    CancelClicked?.Invoke(this, EventArgs.Empty);
                    return;
                }

                if (_confirmRect.Contains(e.Location))
                {
                    ConfirmClicked?.Invoke(this, EventArgs.Empty);
                    return;
                }
            }

            base.OnMouseDown(e);
        }

        private static void DrawActionCircle(Graphics graphics, Rectangle rect, bool hovered)
        {
            using var fillBrush = new SolidBrush(hovered ? Color.FromArgb(150, 255, 255, 255) : Color.FromArgb(78, 255, 255, 255));
            using var borderPen = new Pen(Color.FromArgb(100, 255, 255, 255));
            graphics.FillEllipse(fillBrush, rect);
            graphics.DrawEllipse(borderPen, rect);
        }

        private static void DrawCrossIcon(Graphics graphics, Rectangle rect, bool hovered)
        {
            using var pen = new Pen(hovered ? Color.FromArgb(22, 22, 26) : Color.White, 2.2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };

            graphics.DrawLine(pen, rect.Left + 8, rect.Top + 8, rect.Right - 8, rect.Bottom - 8);
            graphics.DrawLine(pen, rect.Right - 8, rect.Top + 8, rect.Left + 8, rect.Bottom - 8);
        }

        private static void DrawCheckIcon(Graphics graphics, Rectangle rect, bool hovered)
        {
            using var pen = new Pen(hovered ? Color.FromArgb(22, 22, 26) : Color.White, 2.4f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            var points = new[]
            {
                new Point(rect.Left + 7, rect.Top + 15),
                new Point(rect.Left + 12, rect.Top + 20),
                new Point(rect.Right - 7, rect.Top + 9)
            };

            graphics.DrawLines(pen, points);
        }

        private static GraphicsPath CreateRoundedRectPath(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            var diameter = radius * 2;

            path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
            path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270, 90);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();

            return path;
        }
    }
}
