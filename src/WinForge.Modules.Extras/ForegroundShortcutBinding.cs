using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using WinForge.Core;
using static WinForge.Modules.Extras.KeyboardInputSender;

namespace WinForge.Modules.Extras;

internal static class ForegroundApplication
{
    internal static string Normalize(string value) => value.Trim().Trim('"');
    internal static void Validate(string value)
    {
        var normalized = Normalize(value);
        if (normalized.Length > 1024 || normalized.IndexOfAny(['\r', '\n', '*', '?']) >= 0)
            throw new FormatException("Geçerli bir işlem adı veya exe yolu girin.");
    }
    internal static bool Matches(string configured, string name, string? path = null)
    {
        configured = Normalize(configured);
        if (configured.Length == 0) return true;
        if (configured.Contains('\\') || configured.Contains('/'))
            return string.Equals(Environment.ExpandEnvironmentVariables(configured), path, StringComparison.OrdinalIgnoreCase);
        return string.Equals(System.IO.Path.GetFileNameWithoutExtension(configured), System.IO.Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase);
    }
    internal static bool IsFocused(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return true;
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out var pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            var needsPath = configured.Contains('\\') || configured.Contains('/');
            return Matches(configured, process.ProcessName, needsPath ? process.MainModule?.FileName : null);
        }
        catch { return false; }
    }
}

// Unlike RegisterHotKey, this leaves the original keystroke untouched outside the target app.
internal sealed class ForegroundShortcutBinding : IDisposable
{
    private static readonly object Gate = new();
    private static readonly Dictionary<uint, ForegroundShortcutBinding[]> Routes = [];
    private static readonly HashSet<uint> Held = [];
    private static KeyboardHookThread? _hook;
    private readonly AutomationShortcut _shortcut;
    private readonly string _process;
    private readonly Action _action;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private volatile bool _disposed;

    internal ForegroundShortcutBinding(AutomationShortcut shortcut, string process, Action action)
    {
        _shortcut = shortcut;
        _process = process;
        _action = action;
        var key = (uint)shortcut.Key;
        lock (Gate)
        {
            _hook ??= new KeyboardHookThread(Handle);
            Routes[key] = [this, .. Routes.GetValueOrDefault(key, [])];
        }
    }

    private static IntPtr Handle(int code, IntPtr message, IntPtr pointer)
    {
        if (code == 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(pointer);
            if (ProcessInput(message.ToInt32(), info, out var maskMenu))
            {
                if (maskMenu) MaskMenuActivation();
                return new(1);
            }
        }
        return Native.CallNextHookEx(IntPtr.Zero, code, message, pointer);
    }

    private static void MaskMenuActivation()
    {
        INPUT[] inputs =
        [
            new() { Type = 1, Union = new InputUnion { Keyboard = new KEYBDINPUT { VirtualKey = 0xE8 } } },
            new() { Type = 1, Union = new InputUnion { Keyboard = new KEYBDINPUT { VirtualKey = 0xE8, Flags = 2 } } }
        ];
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }
    internal static bool ProcessInput(int message, KBDLLHOOKSTRUCT info, out bool maskMenu, uint? modifiers = null, bool? focused = null)
    {
        maskMenu = false;
        if (!HotkeyService.CanTriggerShortcut(info)) return false;
        var up = message is Native.WM_KEYUP or Native.WM_SYSKEYUP;
        if (!up && message is not (Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN)) return false;
        ForegroundShortcutBinding[] candidates;
        lock (Gate)
        {
            if (Held.Contains(info.vkCode))
            {
                if (up)
                {
                    Held.Remove(info.vkCode);
                    ReleaseHookIfIdle();
                }
                return true;
            }
            if (up || HotkeyService.IsCapturing || !Routes.TryGetValue(info.vkCode, out candidates!)) return false;
        }

        var currentModifiers = modifiers ?? Modifiers();
        foreach (var binding in candidates)
        {
            if (binding._disposed || binding._shortcut.Modifiers != currentModifiers ||
                !(focused ?? ForegroundApplication.IsFocused(binding._process))) continue;
            lock (Gate)
            {
                if (binding._disposed || HotkeyService.IsCapturing) continue;
                Held.Add(info.vkCode);
            }
            binding.Queue();
            maskMenu = (currentModifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Win)) != 0;
            return true;
        }
        return false;
    }

    private void Queue() => _dispatcher.BeginInvoke(new Action(() =>
    {
        if (!_disposed && !HotkeyService.IsCapturing && ForegroundApplication.IsFocused(_process)) _action();
    }));

    private static uint Modifiers() => (Down(0x11) ? 2u : 0) | (Down(0x12) ? 1u : 0) | (Down(0x10) ? 4u : 0) | (Down(0x5B) || Down(0x5C) ? 8u : 0);
    private static bool Down(int key) => (Native.GetAsyncKeyState(key) & 0x8000) != 0;

    private static void ReleaseHookIfIdle()
    {
        if (Routes.Count != 0 || Held.Count != 0) return;
        _hook?.Dispose();
        _hook = null;
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed) return;
            _disposed = true;
            var key = (uint)_shortcut.Key;
            var remaining = Routes[key].Where(binding => binding != this).ToArray();
            if (remaining.Length == 0) Routes.Remove(key);
            else Routes[key] = remaining;
            ReleaseHookIfIdle();
        }
    }
}
