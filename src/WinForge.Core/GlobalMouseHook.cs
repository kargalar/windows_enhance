using System.Windows.Threading;

namespace WinForge.Core;

public sealed class GlobalMouseHook : IDisposable
{
    public readonly record struct Input(int Message, POINT Point, int WheelDelta, int XButton);
    private IDisposable? _subscription;

    public event Action<POINT>? LeftButtonDown;
    public event Action<POINT>? RightButtonDown;
    public event Action<POINT>? MiddleButtonDown;
    public event Action<POINT, int>? XButtonDown;
    public event Action<POINT>? MiddleButtonUp;
    public event Action<POINT, int>? WheelMoved;

    /// <summary>Fast optional filter. True consumes native input. Observers run on the installing dispatcher; never perform blocking work here.</summary>
    public Func<Input, bool>? EventFilter { get; set; }

    /// <summary>Reports callback failures. Reporting must also remain fast and nonblocking.</summary>
    public Action<Exception>? ErrorHandler { get; set; }

    public bool IsInstalled => Volatile.Read(ref _subscription) is not null;

    public void Install(params int[] messages) => Install(allowFullscreen: false, messages);

    public void Install(bool allowFullscreen, params int[] messages)
    {
        if (IsInstalled) return;
        var dispatcher = Dispatcher.CurrentDispatcher;
        IDisposable? subscription = null;
        subscription = MouseInputHook.Subscribe((message, info) =>
        {
            var current = Volatile.Read(ref _subscription);
            if (current is null || current != subscription) return false;
            var input = new Input(message, info.pt, (short)(info.mouseData >> 16), GetXButtonNumber(info.mouseData));
            if (HotkeyService.IsCapturing && input.Message != Native.WM_MBUTTONUP) return false;
            var suppress = Filter(input);
            if (HasObservers(message))
                dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (_subscription == current) NotifyObservers(input);
                }));
            return suppress;
        }, allowFullscreen, messages.Length > 0 ? messages :
            [Native.WM_LBUTTONDOWN, Native.WM_RBUTTONDOWN, Native.WM_MBUTTONDOWN, Native.WM_XBUTTONDOWN,
                Native.WM_MBUTTONUP, Native.WM_MOUSEWHEEL]);
        Volatile.Write(ref _subscription, subscription);
    }

    internal bool ProcessInput(Input input)
    {
        if (HotkeyService.IsCapturing && input.Message != Native.WM_MBUTTONUP) return false;
        var suppress = Filter(input);
        NotifyObservers(input);
        return suppress;
    }

    private bool Filter(Input input)
    {
        try { return EventFilter?.Invoke(input) == true; }
        catch (Exception exception) { ReportError(exception); return false; }
    }

    private bool HasObservers(int message) => message switch
    {
        Native.WM_LBUTTONDOWN => LeftButtonDown is not null,
        Native.WM_RBUTTONDOWN => RightButtonDown is not null,
        Native.WM_MBUTTONDOWN => MiddleButtonDown is not null,
        Native.WM_XBUTTONDOWN => XButtonDown is not null,
        Native.WM_MBUTTONUP => MiddleButtonUp is not null,
        Native.WM_MOUSEWHEEL => WheelMoved is not null,
        _ => false
    };

    private void NotifyObservers(Input input)
    {
        switch (input.Message)
        {
            case Native.WM_LBUTTONDOWN: Notify(LeftButtonDown, input.Point); break;
            case Native.WM_RBUTTONDOWN: Notify(RightButtonDown, input.Point); break;
            case Native.WM_MBUTTONDOWN: Notify(MiddleButtonDown, input.Point); break;
            case Native.WM_XBUTTONDOWN:
                if (input.XButton != 0) Notify(XButtonDown, input.Point, input.XButton);
                break;
            case Native.WM_MBUTTONUP: Notify(MiddleButtonUp, input.Point); break;
            case Native.WM_MOUSEWHEEL: Notify(WheelMoved, input.Point, input.WheelDelta); break;
        }
    }

    private void Notify<T>(Action<T>? observers, T value)
    {
        if (observers is null) return;
        foreach (Action<T> observer in observers.GetInvocationList())
        {
            try { observer(value); }
            catch (Exception exception) { ReportError(exception); }
        }
    }

    private void Notify<T1, T2>(Action<T1, T2>? observers, T1 first, T2 second)
    {
        if (observers is null) return;
        foreach (Action<T1, T2> observer in observers.GetInvocationList())
        {
            try { observer(first, second); }
            catch (Exception exception) { ReportError(exception); }
        }
    }

    private void ReportError(Exception exception)
    {
        try { ErrorHandler?.Invoke(exception); }
        catch { /* Logging cannot escape through the native hook or change input consumption. */ }
    }

    internal static int GetXButtonNumber(uint mouseData)
    {
        var button = (int)((mouseData >> 16) & 0xffff);
        return button is 1 or 2 ? button : 0;
    }

    public void Dispose() => Interlocked.Exchange(ref _subscription, null)?.Dispose();
}
