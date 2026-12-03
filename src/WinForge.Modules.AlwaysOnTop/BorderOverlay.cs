using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WinForge.Core;

namespace WinForge.Modules.AlwaysOnTop;

public sealed class BorderOverlay : Window
{
    private readonly IntPtr _target;
    private readonly Border _frame;
    private readonly List<WindowEventObserver> _observers = [];
    private readonly Action<Exception> _onError;
    private DispatcherOperation? _pending;
    private bool _stopped;

    public BorderOverlay(IntPtr target, Color color, double thickness) : this(target, color, thickness, _ => { }) { }

    internal BorderOverlay(IntPtr target, Color color, double thickness, Action<Exception> onError)
    {
        _target = target;
        _onError = onError;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _frame = new Border
        {
            BorderBrush = new SolidColorBrush(color),
            BorderThickness = new Thickness(thickness),
            CornerRadius = new CornerRadius(9),
            Background = Brushes.Transparent
        };

        Content = _frame;

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var style = Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE).ToInt64();
            style |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW;
            Native.SetWindowLongPtr(handle, Native.GWL_EXSTYLE, new IntPtr(style));
        };

    }

    public void SetStyle(Color color, double thickness)
    {
        _frame.BorderBrush = new SolidColorBrush(color);
        _frame.BorderThickness = new Thickness(thickness);
    }

    public void Start()
    {
        if (_stopped || _observers.Count != 0) return;
        var thread = Native.GetWindowThreadProcessId(_target, out _);
        if (thread == 0) throw new InvalidOperationException("Sabitlediğiniz pencere kapandı.");
        Subscribe(WindowEventObserver.ObjectDestroy, WindowEventObserver.ObjectLocationChange, thread);
        Subscribe(WindowEventObserver.MinimizeStart, WindowEventObserver.MinimizeEnd, thread);
        Subscribe(WindowEventObserver.ObjectCloaked, WindowEventObserver.ObjectUncloaked, thread);
        Track();
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _pending?.Abort();
        _pending = null;
        foreach (var observer in _observers)
        {
            try { observer.Dispose(); }
            catch (Exception error) { _onError(error); }
        }
        _observers.Clear();
        Close();
    }

    private void Subscribe(uint first, uint last, uint thread) =>
        _observers.Add(new WindowEventObserver(first, last, OnWindowEvent, _onError, thread));

    private void OnWindowEvent(WindowEventObserver.WindowEvent change)
    {
        if (_stopped || change.Window != _target) return;
        if (change.Kind == WindowEventObserver.ObjectDestroy)
        {
            Stop();
            return;
        }
        if (_pending is not null || change.Kind is not
            (WindowEventObserver.ObjectShow or WindowEventObserver.ObjectHide or WindowEventObserver.ObjectLocationChange or
             WindowEventObserver.MinimizeStart or WindowEventObserver.MinimizeEnd or
             WindowEventObserver.ObjectCloaked or WindowEventObserver.ObjectUncloaked)) return;
        _pending = Dispatcher.InvokeAsync(() =>
        {
            _pending = null;
            try { Track(); }
            catch (Exception error) { _onError(error); }
        }, DispatcherPriority.Render);
    }

    private void Track()
    {
        if (!Native.IsWindowVisible(_target) || Native.IsIconic(_target) ||
            (GetCloaked(_target, 14 /* DWMWA_CLOAKED */, out var cloaked, sizeof(int)) == 0 && cloaked != 0))
        {
            if (IsVisible) Hide();
            return;
        }

        var scale = Native.GetDpiForWindow(_target) / 96.0;
        if (scale <= 0) scale = 1.0;

        RECT rect;
        if (Native.DwmGetWindowAttribute(_target, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) != 0)
            Native.GetWindowRect(_target, out rect);

        var width = (rect.Right - rect.Left) / scale;
        var height = (rect.Bottom - rect.Top) / scale;
        if (width < 4 || height < 4)
        {
            if (IsVisible) Hide();
            return;
        }

        Left = rect.Left / scale;
        Top = rect.Top / scale;
        Width = width;
        Height = height;

        if (!IsVisible) Show();
    }

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int GetCloaked(IntPtr window, int attribute, out int value, int size);
}
