using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using WinForge.Core;
using static WinForge.Modules.NetSpeed.TaskbarIndicatorPlacement;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Localization = WinForge.Core.Localization;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.Windows.Shapes.Path;
using SystemColors = System.Windows.SystemColors;

namespace WinForge.Modules.NetSpeed;

internal sealed class NetworkBadge : IDisposable
{
    private const uint NoZOrder = 0x0004;
    private const uint ShowWindow = 0x0040;
    private const uint HideWindow = 0x0080;
    private const uint KeepGeometry = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
    private const uint PreviousWindow = 3;
    private readonly Border _card = new() { CornerRadius = new(8), BorderThickness = new(1),
        UseLayoutRounding = true, ClipToBounds = true, IsHitTestVisible = false };
    private readonly Direction _download = new("M7,2 L7,11 M3,7 L7,11 11,7", "İndirme", "Download");
    private readonly Direction _upload = new("M7,11 L7,2 M3,6 L7,2 11,6", "Yükleme", "Upload");
    private readonly Border _divider = new();
    private HwndSource? _source;
    private Placement? _lastPlacement;
    private IntPtr _lastTaskbar;

    internal double Width { get; private set; }
    internal double Height { get; private set; }
    internal IntPtr Handle => _source?.Handle ?? IntPtr.Zero;

    internal void SetLayout(int fontSize, bool download, bool upload, bool stacked)
    {
        var panel = new StackPanel { Orientation = stacked ? Orientation.Vertical : Orientation.Horizontal };
        var rowWidth = _download.SetFontSize(fontSize);
        _upload.SetFontSize(fontSize);
        var rowHeight = Math.Max(16, fontSize + 5);
        var two = download && upload;

        _card.Padding = stacked ? new Thickness(8, 2, 8, 2) : new Thickness(8, 0, 8, 0);
        _download.Row.Height = _upload.Row.Height = rowHeight;
        _download.Row.VerticalAlignment = _upload.Row.VerticalAlignment = VerticalAlignment.Center;
        _divider.Width = stacked ? double.NaN : 1;
        _divider.Height = stacked ? 1 : Math.Max(12, fontSize);
        _divider.Margin = stacked ? new Thickness(1, 0, 1, 0) : new Thickness(6, 0, 6, 0);
        _divider.VerticalAlignment = VerticalAlignment.Center;

        // Reparent the retained text blocks when switching between row and column layouts.
        if (_card.Child is StackPanel oldPanel) oldPanel.Children.Clear();
        if (download) panel.Children.Add(_download.Row);
        if (two) panel.Children.Add(_divider);
        if (upload) panel.Children.Add(_upload.Row);
        panel.VerticalAlignment = VerticalAlignment.Center;
        panel.HorizontalAlignment = HorizontalAlignment.Center;
        _card.Child = panel;
        Width = rowWidth * (two && !stacked ? 2 : 1) + (two && !stacked ? 13 : 0) + 18;
        Height = stacked ? rowHeight * 2 + 7 : Math.Max(27, rowHeight + 8);
    }

    internal void SetRate(RateText download, RateText upload)
    {
        _download.SetRate(download);
        _upload.SetRate(upload);
    }

    internal void RefreshTheme()
    {
        if (SystemParameters.HighContrast)
        {
            SetPalette(SystemColors.WindowBrush, SystemColors.WindowTextBrush, SystemColors.WindowTextBrush,
                SystemColors.WindowTextBrush, SystemColors.WindowTextBrush, SystemColors.WindowTextBrush);
            return;
        }

        var light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 0) is int value && value != 0;
        if (light)
            SetPalette(Solid(0xF4F6F8, 245), Solid(0x172334), Solid(0x475569),
                Solid(0x00628F), Solid(0x6540A1), Solid(0x475569, 72));
        else
            SetPalette(Solid(0x20252E, 245), Solid(0xF3F6FC), Solid(0xBEC9D8),
                Solid(0x78D6FF), Solid(0xD3B9FF), Solid(0xBEC9D8, 72));
    }

    private void SetPalette(Brush background, Brush text, Brush secondary, Brush download, Brush upload, Brush line)
    {
        _card.Background = background;
        _card.BorderBrush = line;
        _divider.Background = line;
        _download.SetPalette(text, secondary, download);
        _upload.SetPalette(text, secondary, upload);
    }

    internal void Place(Placement placement, IntPtr taskbar)
    {
        if (!Native.IsWindow(taskbar))
        {
            Hide();
            return;
        }

        if (_source is null)
        {
            const int popup = unchecked((int)0x80000000);
            _source = new HwndSource(new HwndSourceParameters("WinForge Network Speed", placement.Width, placement.Height)
            {
                WindowStyle = popup,
                ExtendedWindowStyle = Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT,
                PositionX = placement.Left,
                PositionY = placement.Top,
                UsesPerPixelOpacity = true
            }) { RootVisual = _card };
        }

        var handle = _source.Handle;
        var showing = !Native.IsWindowVisible(handle);
        KeepAboveTaskbar(handle, taskbar, showing);

        if (showing || _lastPlacement != placement)
        {
            _lastPlacement = null;
            var flags = NoZOrder | Native.SWP_NOACTIVATE | (showing ? ShowWindow : 0);
            if (!Native.SetWindowPos(handle, IntPtr.Zero, placement.Left, placement.Top, placement.Width, placement.Height,
                flags))
            {
                Hide();
                return;
            }
            // WPF can process a DPI change during the move and adjust the window rectangle.
            if (Native.GetWindowRect(handle, out var bounds) && bounds.Left == placement.Left && bounds.Top == placement.Top &&
                bounds.Right - bounds.Left == placement.Width && bounds.Bottom - bounds.Top == placement.Height)
                _lastPlacement = placement;
            PerformanceTrace.Record("netSpeed.geometrySent", 0);
        }
    }

    private void KeepAboveTaskbar(IntPtr handle, IntPtr taskbar, bool showing)
    {
        var previous = Native.GetWindow(taskbar, PreviousWindow);
        var topmost = IsTopmost(taskbar);
        var sameTopmostStyle = IsTopmost(handle) == topmost;
        // Leave already visible shell menus above us. Repair order when Explorer raises the bar.
        if (sameTopmostStyle && (previous == handle || (!showing && _lastTaskbar == taskbar && HasPrecedingWindow(previous, handle))))
            return;

        // Match the taskbar's topmost style. Explorer can still be above us while Start or Search is open.
        var insertAfter = previous != IntPtr.Zero && previous != handle && IsTopmost(previous) == topmost
            ? previous : topmost ? Native.HWND_TOPMOST : Native.HWND_NOTOPMOST;
        if (Native.SetWindowPos(handle, insertAfter, 0, 0, 0, 0, KeepGeometry))
            _lastTaskbar = taskbar;

    }

    private static bool HasPrecedingWindow(IntPtr previous, IntPtr handle)
    {
        for (var current = previous; current != IntPtr.Zero; current = Native.GetWindow(current, PreviousWindow))
            if (current == handle) return true;
        return false;
    }

    internal void Hide()
    {
        if (Handle != IntPtr.Zero && Native.IsWindowVisible(Handle))
            Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, KeepGeometry | NoZOrder | HideWindow);
    }

    public void Dispose()
    {
        _source?.Dispose();
        _source = null;
    }

    private static bool IsTopmost(IntPtr window) =>
        (Native.GetWindowLongPtr(window, Native.GWL_EXSTYLE).ToInt64() & Native.WS_EX_TOPMOST) != 0;

    private static SolidColorBrush Solid(uint rgb, byte opacity = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(opacity, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private sealed class Direction
    {
        private readonly string _turkishName;
        private readonly string _englishName;
        private readonly Path _arrow;
        private readonly TextBlock _value = new()
        {
            FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        private readonly TextBlock _unit = new() { VerticalAlignment = VerticalAlignment.Center };
        private string _accessibleText = "";

        internal Direction(string arrow, string turkishName, string englishName)
        {
            _turkishName = turkishName;
            _englishName = englishName;
            Row = new Grid();
            TextElement.SetFontFamily(Row, new FontFamily("Segoe UI Variable Text, Segoe UI"));
            Typography.SetNumeralAlignment(_value, FontNumeralAlignment.Tabular);
            _arrow = new Path
            {
                Data = Geometry.Parse(arrow), Stretch = Stretch.Uniform, StrokeThickness = 1.45,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Width = 9, Height = 11, VerticalAlignment = VerticalAlignment.Center
            };
            foreach (var element in new FrameworkElement[] { _arrow, _value, _unit })
            {
                Grid.SetColumn(element, Row.Children.Count);
                Row.ColumnDefinitions.Add(new());
                Row.Children.Add(element);
            }
            _unit.Margin = new Thickness(4, 0, 0, 0);
        }

        internal Grid Row { get; }

        internal double SetFontSize(int fontSize)
        {
            _value.FontSize = fontSize;
            _unit.FontSize = Math.Max(8, fontSize * .84);
            var icon = Math.Max(12, fontSize);
            var value = Math.Ceiling(fontSize * 3.6);
            var unit = Math.Ceiling(_unit.FontSize * 2.95) + 4;
            Row.ColumnDefinitions[0].Width = new(icon);
            Row.ColumnDefinitions[1].Width = new(value);
            Row.ColumnDefinitions[2].Width = new(unit);
            return icon + value + unit;
        }

        internal void SetRate(RateText rate)
        {
            _value.Text = rate.Value;
            _unit.Text = rate.Unit;
            var label = Localization.IsTurkish() ? _turkishName : _englishName;
            var text = $"{label} {rate.Value} {rate.Unit}".TrimEnd();
            if (_accessibleText == text) return;
            _accessibleText = text;
            AutomationProperties.SetName(_value, text);
        }

        internal void SetPalette(Brush text, Brush secondary, Brush accent)
        {
            _value.Foreground = text;
            _unit.Foreground = secondary;
            _arrow.Stroke = accent;
        }
    }
}
