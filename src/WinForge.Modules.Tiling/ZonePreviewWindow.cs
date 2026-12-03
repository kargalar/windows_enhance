using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using WinForge.Core;

namespace WinForge.Modules.Tiling;

internal sealed class ZonePreviewWindow : Window
{
    private readonly IFeatureUiSurface uiSurface;
    private PreviewStyle? _style;
    private RECT[] _zones = [];
    private readonly HashSet<int> _selection = [];
    private RECT? _positionedArea;

    private readonly record struct PreviewStyle(RECT Area, double Scale, RECT? Merged, bool ShowNumbers,
        string ActiveColor, string InactiveColor, int BorderThickness);

    public ZonePreviewWindow(IFeatureUiService? featureUi)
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
        uiSurface = featureUi?.CreateSurface("tiling-zone-preview")
            ?? throw new InvalidOperationException("Döşeme alanı önizlemesi için React arayüzü gerekli.");
        Content = uiSurface.Element;
        Closed += (_, _) => uiSurface.Dispose();
        DpiChanged += (_, _) => _positionedArea = null;

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var style = Native.GetWindowLongPtr(handle, Native.GWL_EXSTYLE).ToInt64();
            style |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW;
            Native.SetWindowLongPtr(handle, Native.GWL_EXSTYLE, new IntPtr(style));
        };
    }

    public void ShowZones(RECT workArea, IReadOnlyList<RECT> zones, IReadOnlyCollection<int> selectedZones, double scale,
        RECT? mergedBounds = null, bool showNumbers = true, string activeColor = "#4CC2FF",
        string inactiveColor = "#6B6B6B", int borderThickness = 2)
    {
        var style = new PreviewStyle(workArea, scale, mergedBounds, showNumbers, activeColor, inactiveColor, Math.Clamp(borderThickness, 1, 12));
        if (_style != style || !_selection.SetEquals(selectedZones) || !_zones.SequenceEqual(zones))
        {
            if (_style?.Scale != scale) _positionedArea = null;
            UpdateState(style, zones, selectedZones);
            _style = style;
            _zones = zones.ToArray();
            _selection.Clear();
            _selection.UnionWith(selectedZones);
        }

        if (!IsVisible) Show();
        if (_positionedArea is { } positioned && positioned.Equals(workArea)) return;
        var handle = new WindowInteropHelper(this).Handle;
        _positionedArea = workArea;
        if (!Native.SetWindowPos(handle, Native.HWND_TOPMOST, workArea.Left, workArea.Top,
            workArea.Right - workArea.Left, workArea.Bottom - workArea.Top, Native.SWP_NOACTIVATE))
            _positionedArea = null;
    }

    private void UpdateState(PreviewStyle style, IReadOnlyList<RECT> zones, IReadOnlyCollection<int> selectedZones)
    {
        var workArea = style.Area;
        var scale = style.Scale;
        Width = (workArea.Right - workArea.Left) / scale;
        Height = (workArea.Bottom - workArea.Top) / scale;
        uiSurface.SetState(new
        {
            zones = zones.Select((zone, index) => new
            {
                index,
                x = (zone.Left - workArea.Left) / scale,
                y = (zone.Top - workArea.Top) / scale,
                width = (zone.Right - zone.Left) / scale,
                height = (zone.Bottom - zone.Top) / scale,
                active = selectedZones.Contains(index)
            }).ToArray(),
            width = Width,
            height = Height,
            showNumbers = style.ShowNumbers,
            activeColor = style.ActiveColor,
            inactiveColor = style.InactiveColor,
            borderThickness = style.BorderThickness,
            merged = style.Merged is { } span ? new
            {
                x = (span.Left - workArea.Left) / scale,
                y = (span.Top - workArea.Top) / scale,
                width = (span.Right - span.Left) / scale,
                height = (span.Bottom - span.Top) / scale
            } : null
        });
    }

    public void ClosePreview()
    {
        _positionedArea = null;
        if (IsVisible) Hide();
    }
}
