using System.Windows.Threading;
using WinForge.Core;

namespace WinForge.Modules.Extras;

public sealed class ExplorerMouseNavigationModule : ITweakModule
{
    private IModuleContext _context = null!;
    private IDisposable? _hook;
    private volatile bool _held;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    public string Id => "explorer-mouse-navigation";
    public string Name => "Gezgin Fare Gezinmesi";
    public string Category => "Gezgin";
    public string Description => "Dosya Gezgini’nde orta fare tuşuyla bir üst klasöre çıkın.";
    public string? Warning => null;
    public bool IsActive { get; private set; }
    public IReadOnlyList<SettingDescriptor> Settings { get; } = [new()
    {
        Key = "middle-up", Label = "Orta fare tuşuyla üst klasöre çık", Kind = SettingKind.Toggle, Default = true,
        Description = "Yalnızca odaktaki Dosya Gezgini penceresinde çalışır. Ctrl, Alt, Shift veya Win ile yapılan tıklamalar korunur."
    }];

    public void Initialize(IModuleContext context) => _context = context;
    public void Activate() { IsActive = true; try { Apply(); } catch { Deactivate(); throw; } }
    public void Deactivate()
    {
        IsActive = false;
        Interlocked.Exchange(ref _hook, null)?.Dispose();
        _held = false;
    }
    public void Apply()
    {
        if (!IsActive || !_context.Settings.GetBool("middle-up", true))
        {
            Interlocked.Exchange(ref _hook, null)?.Dispose();
            _held = false;
            return;
        }
        _hook ??= MouseInputHook.Subscribe((message, info) =>
            (info.flags & 1) == 0 && ProcessInput(message, info.pt),
            allowFullscreen: true, Native.WM_MBUTTONDOWN, Native.WM_MBUTTONUP);
    }
    internal bool ProcessInput(int message, POINT point)
    {
        if (message == Native.WM_MBUTTONUP && _held) { _held = false; return true; }
        if (!IsActive || HotkeyService.IsCapturing || message != Native.WM_MBUTTONDOWN) return false;
        if (_held) return true;
        if (ActionInput.Modifiers != 0) return false;
        var target = Native.GetForegroundWindow();
        if (Native.ClassNameOf(target) is not ("CabinetWClass" or "ExploreWClass")) return false;
        var hovered = Native.GetAncestor(Native.WindowFromPoint(point), Native.GA_ROOT);
        if (hovered != target) return false;
        Native.GetWindowThreadProcessId(target, out var pid);
        if (!string.Equals(Native.ProcessNameOf(pid), "explorer", StringComparison.OrdinalIgnoreCase)) return false;
        _held = true;
        var hook = Volatile.Read(ref _hook);
        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsActive || hook is null || _hook != hook || HotkeyService.IsCapturing || Native.GetForegroundWindow() != target || ActionInput.Modifiers != 0) return;
            try { ActionInput.Chord(0x12, 0x26); }
            catch (Exception error) { _context.Log.Error("Gezgin üst klasöre geçemedi.", error); }
        }));
        return true;
    }
    internal static bool ShouldNavigate(string windowClass, IntPtr foreground, IntPtr hovered, uint modifiers) =>
        windowClass is "CabinetWClass" or "ExploreWClass" && foreground != IntPtr.Zero && foreground == hovered && modifiers == 0;
}
