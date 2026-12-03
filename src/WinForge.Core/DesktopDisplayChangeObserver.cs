using System.Windows.Interop;

namespace WinForge.Core;

/// <summary>Receives display and work-area broadcasts on the owning dispatcher.</summary>
public sealed class DesktopDisplayChangeObserver : IDisposable
{
    private const int DisplayChange = 0x007E;
    private const int SetWorkArea = 0x002F;
    private readonly HwndSource _source;
    private readonly Action _changed;

    public DesktopDisplayChangeObserver(Action changed)
    {
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        // Broadcasts reach top-level windows. This window stays hidden and never takes focus.
        _source = new HwndSource(new HwndSourceParameters("WinForge display changes")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP
            ExtendedWindowStyle = (int)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE),
            Width = 0,
            Height = 0
        });
        _source.AddHook(OnMessage);
    }

    internal nint Handle => _source.Handle;

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == DisplayChange || (message == Native.WM_SETTINGCHANGE && wParam == SetWorkArea)) _changed();
        return 0;
    }

    public void Dispose() => _source.Dispose();
}
