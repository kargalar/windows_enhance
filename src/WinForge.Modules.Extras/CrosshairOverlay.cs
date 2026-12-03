using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WinForge.Core;

namespace WinForge.Modules.Extras;

internal sealed class CrosshairOverlay : Window
{
    private const uint MonitorDefaultToNearest = 2;
    private readonly CrosshairDrawing _drawing = new();
    private readonly DispatcherTimer _timer;
    private RECT? _bounds;

    public CrosshairOverlay()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;
        Focusable = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _drawing;
        DpiChanged += (_, _) => _bounds = null;

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var style = Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE).ToInt64();
            style |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW;
            Native.SetWindowLongPtr(handle, Native.GWL_EXSTYLE, new IntPtr(style));
        };

        _timer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _timer.Tick += (_, _) => UpdateCursor();
    }

    public void Start(Color color, int opacity, int centerRadius, int thickness, int borderSize, int fixedLength)
    {
        _drawing.Configure(color, Math.Clamp(opacity, 10, 100), Math.Clamp(centerRadius, 0, 100),
            Math.Clamp(thickness, 1, 20), Math.Clamp(borderSize, 0, 10), Math.Clamp(fixedLength, 0, 4000));
        if (!IsVisible) Show();
        UpdateCursor();
        _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
        _bounds = null;
        if (IsVisible) Hide();
    }

    private void UpdateCursor()
    {
        if (!Native.GetCursorPos(out var cursor)) return;
        var monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return;

        var bounds = info.Monitor;
        if (_bounds is not { } previous || previous.Left != bounds.Left || previous.Top != bounds.Top ||
            previous.Right != bounds.Right || previous.Bottom != bounds.Bottom)
        {
            var handle = new WindowInteropHelper(this).Handle;
            _bounds = bounds;
            if (handle == IntPtr.Zero || !Native.SetWindowPos(handle, Native.HWND_TOPMOST, bounds.Left, bounds.Top,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, Native.SWP_NOACTIVATE))
            {
                _bounds = null;
                return;
            }
        }
        _drawing.MoveCenter(new Point(cursor.X - bounds.Left, cursor.Y - bounds.Top));
    }

    private sealed class CrosshairDrawing : FrameworkElement
    {
        private Point _center;
        private Pen? _stroke;
        private Pen? _border;
        private int _radius;
        private double _halfLength;

        internal void Configure(Color color, int opacity, int radius, int thickness, int borderSize, int fixedLength)
        {
            _radius = radius;
            _halfLength = fixedLength == 0 ? double.PositiveInfinity : fixedLength / 2.0;
            _stroke = CreatePen(Color.FromArgb((byte)Math.Round(255 * opacity / 100.0), color.R, color.G, color.B), thickness);
            _border = borderSize > 0 ? CreatePen(Color.FromArgb((byte)opacity, 0, 0, 0), thickness + borderSize * 2) : null;
            InvalidateVisual();
        }

        internal void MoveCenter(Point center)
        {
            if (_center == center) return;
            _center = center;
            InvalidateVisual();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) => InvalidateVisual();

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_stroke is null) return;
            var dpi = VisualTreeHelper.GetDpi(this);
            var x = _center.X / dpi.DpiScaleX;
            var y = _center.Y / dpi.DpiScaleY;
            var left = Math.Max(0, x - _halfLength);
            var right = Math.Min(RenderSize.Width, x + _halfLength);
            var top = Math.Max(0, y - _halfLength);
            var bottom = Math.Min(RenderSize.Height, y + _halfLength);
            DrawSegment(left, y, Math.Max(left, x - _radius), y);
            DrawSegment(Math.Min(right, x + _radius), y, right, y);
            DrawSegment(x, top, x, Math.Max(top, y - _radius));
            DrawSegment(x, Math.Min(bottom, y + _radius), x, bottom);

            void DrawSegment(double x1, double y1, double x2, double y2)
            {
                if (x2 <= x1 && y2 <= y1) return;
                var start = new Point(x1, y1);
                var end = new Point(x2, y2);
                if (_border is not null) drawingContext.DrawLine(_border, start, end);
                drawingContext.DrawLine(_stroke, start, end);
            }
        }

        private static Pen CreatePen(Color color, int thickness)
        {
            var pen = new Pen(new SolidColorBrush(color), thickness) { StartLineCap = PenLineCap.Square, EndLineCap = PenLineCap.Square };
            pen.Freeze();
            return pen;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
