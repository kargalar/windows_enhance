using System.Collections.Concurrent;
using System.Windows.Interop;
using System.Windows.Input;
using System.Runtime.InteropServices;
using System.ComponentModel;

namespace WinForge.Core;

public sealed class HotkeyService : IHotkeyService, IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HwndMessage = -3;
    private const uint ExtendedKey = 0x01;
    private const uint LowerIntegrityInput = 0x02;
    private const uint InjectedInput = 0x10;
    public const uint GeneratedVolumeKeyMarker = 0x57464B59;
    private static int _captureScopes;
    public static bool IsCapturing => Volatile.Read(ref _captureScopes) > 0;

    private readonly HwndSource _source;
    private readonly Dictionary<int, Action> _actions = new();
    private readonly Dictionary<int, (uint Modifiers, uint Key)> _shortcuts = new();
    private readonly Dictionary<int, string> _owners = new();
    private readonly HashSet<int> _registered = new();
    private readonly HashSet<int> _fallback = new();
    private readonly ConcurrentDictionary<uint, byte> _heldFallbackKeys = new();
    private volatile Dictionary<uint, FallbackBinding[]> _fallbackBindings = new();
    private readonly record struct FallbackBinding(int Id, uint Modifiers);
    private KeyboardHookThread? _keyboardHook;
    private int _suspensions;
    private int _captureGeneration;
    private volatile bool _disposed;
    private int _nextId = 0x0F00;

    public HotkeyService()
    {
        var parameters = new HwndSourceParameters("WinForgeHotkeys")
        {
            ParentWindow = new IntPtr(HwndMessage),
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey || _suspensions != 0) return IntPtr.Zero;

        var id = wParam.ToInt32();
        if (_actions.TryGetValue(id, out var callback))
        {
            handled = true;
            try
            {
                callback();
            }
            catch
            {
                // A hotkey callback must not take the message loop down.
            }
        }

        return IntPtr.Zero;
    }

    public IDisposable Register(uint modifiers, uint virtualKey, Action callback) =>
        Register(modifiers, virtualKey, callback, "WinForge");

    public IDisposable Register(uint modifiers, uint virtualKey, Action callback, string owner) =>
        Add(modifiers, virtualKey, owner, callback);

    public IDisposable Reserve(uint modifiers, uint virtualKey, string owner) =>
        Add(modifiers, virtualKey, owner, null);

    private IDisposable Add(uint modifiers, uint virtualKey, string owner, Action? callback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        modifiers &= ~HotkeyModifiers.NoRepeat;
        foreach (var (existingId, shortcut) in _shortcuts)
            if (shortcut == (modifiers, virtualKey))
                throw new InvalidOperationException($"{FormatShortcut(modifiers, virtualKey)} kısayolu WinForge içinde kullanılıyor: {_owners[existingId]}.");
        var id = ++_nextId;
        if (_suspensions == 0 && callback is not null) RegisterNativeOrFallback(id, modifiers, virtualKey);

        _shortcuts[id] = (modifiers, virtualKey);
        _owners[id] = owner;
        if (callback is not null) _actions[id] = callback;
        if (_fallback.Contains(id)) PublishFallbackBindings();
        return new Registration(this, id);
    }

    /// <summary>Release native keys while a shortcut field is being edited.</summary>
    public IDisposable Suspend()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Interlocked.Increment(ref _captureScopes);
        if (_suspensions++ == 0)
        {
            Interlocked.Increment(ref _captureGeneration);
            foreach (var id in _registered) Native.UnregisterHotKey(_source.Handle, id);
            _registered.Clear();
            _fallback.Clear();
            PublishFallbackBindings();
        }
        return new Suspension(this);
    }

    private void Resume()
    {
        if (_disposed) return;
        Interlocked.Decrement(ref _captureScopes);
        if (--_suspensions != 0) return;
        var failures = new List<string>();
        foreach (var (id, shortcut) in _shortcuts)
        {
            if (!_actions.ContainsKey(id)) continue;
            try { RegisterNativeOrFallback(id, shortcut.Modifiers, shortcut.Key); }
            catch (InvalidOperationException error) { failures.Add($"{_owners[id]}: {error.Message}"); }
        }
        PublishFallbackBindings();
        if (failures.Count > 0) throw new InvalidOperationException("Kısayollar geri açılamadı: " + string.Join(", ", failures));
    }

    private void Unregister(int id)
    {
        _actions.Remove(id);
        _shortcuts.Remove(id);
        _owners.Remove(id);
        if (_fallback.Remove(id)) PublishFallbackBindings();
        if (_registered.Remove(id)) Native.UnregisterHotKey(_source.Handle, id);
    }

    private static InvalidOperationException RegistrationError(uint modifiers, uint key, int error)
    {
        var shortcut = FormatShortcut(modifiers, key);
        return new InvalidOperationException($"{shortcut} kısayolu kaydedilemedi: {new Win32Exception(error).Message} (Windows hata kodu: {error}).");
    }

    private void RegisterNativeOrFallback(int id, uint modifiers, uint key)
    {
        // Volume shortcuts must be visible to the keyboard hook chain before the media flyout handles the key.
        // Intercept Caps Lock before it toggles and Win+V before Explorer opens its history.
        // Override the system's Ctrl+Esc and Alt+Esc actions before Windows handles them.
        var useHook = key == 0x14 || IsVolumeKey(key) || IsClipboardShortcut(modifiers, key) ||
            (key == 0x1B && modifiers is HotkeyModifiers.Control or HotkeyModifiers.Alt);
        if (!useHook)
        {
            if (Native.RegisterHotKey(_source.Handle, id, modifiers | HotkeyModifiers.NoRepeat, key))
            {
                _registered.Add(id);
                return;
            }
            var error = Marshal.GetLastWin32Error();
            if (error != 1409) throw RegistrationError(modifiers, key, error);
        }

        try { _keyboardHook ??= new KeyboardHookThread(HandleFallback); }
        catch (Win32Exception error) { throw RegistrationError(modifiers, key, error.NativeErrorCode); }
        _fallback.Add(id);
    }

    private IntPtr HandleFallback(int code, IntPtr message, IntPtr data)
    {
        if (code == 0)
        {
            var input = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(data);
            if (CanTriggerShortcut(input) && ProcessFallback(message.ToInt32(), input.vkCode)) return new IntPtr(1);
        }
        return Native.CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    private void PublishFallbackBindings() =>
        _fallbackBindings = _fallback.GroupBy(id => _shortcuts[id].Key)
            .ToDictionary(group => group.Key, group => group.Select(id => new FallbackBinding(id, _shortcuts[id].Modifiers)).ToArray());

    private static bool Down(int key) => (Native.GetAsyncKeyState(key) & 0x8000) != 0;

    private static uint ReadModifiers() =>
        (Down(0x11) ? HotkeyModifiers.Control : 0) | (Down(0x12) ? HotkeyModifiers.Alt : 0) |
        (Down(0x10) ? HotkeyModifiers.Shift : 0) | (Down(0x5B) || Down(0x5C) ? HotkeyModifiers.Win : 0);

    public static bool IsVolumeKey(uint key) => key is >= 0xAD and <= 0xAF;

    // Windows translates HID consumer-volume reports into extended virtual keys without a scan code.
    public static bool CanTriggerShortcut(KBDLLHOOKSTRUCT input) =>
        (input.flags & InjectedInput) == 0 ||
        (IsVolumeKey(input.vkCode) && input.scanCode == 0 &&
            (input.flags & (ExtendedKey | LowerIntegrityInput)) == ExtendedKey &&
            input.dwExtraInfo != (UIntPtr)GeneratedVolumeKeyMarker);

    private static bool IsClipboardShortcut(uint modifiers, uint key) =>
        modifiers == HotkeyModifiers.Win && key == 'V';

    internal bool ProcessFallback(int message, uint key, uint? modifiers = null)
    {
        if (message is Native.WM_KEYUP or Native.WM_SYSKEYUP)
            return _heldFallbackKeys.TryRemove(key, out _);
        if (message is not (Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN)) return false;
        if (_heldFallbackKeys.ContainsKey(key)) return true;
        var generation = Volatile.Read(ref _captureGeneration);
        if (_disposed || IsCapturing || !_fallbackBindings.TryGetValue(key, out var bindings)) return false;
        var activeModifiers = modifiers ?? ReadModifiers();
        foreach (var binding in bindings)
        {
            if (binding.Modifiers != activeModifiers) continue;
            var id = binding.Id;
            _heldFallbackKeys.TryAdd(key, 0);
            // Keep the native hook fast and do not let an action dispose it mid-callback.
            _source.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed || IsCapturing || generation != _captureGeneration || !_fallback.Contains(id)) return;
                if (_actions.TryGetValue(id, out var callback))
                    try { callback(); } catch { /* Match WM_HOTKEY callback isolation. */ }
            }));
            if (modifiers is null && IsClipboardShortcut(activeModifiers, key)) FocusedTextOutput.MaskWindowsKeyRelease();
            return true;
        }
        return false;
    }

    private static string FormatShortcut(uint modifiers, uint key)
    {
        var parts = new List<string>();
        if ((modifiers & HotkeyModifiers.Control) != 0) parts.Add("Ctrl");
        if ((modifiers & HotkeyModifiers.Alt) != 0) parts.Add("Alt");
        if ((modifiers & HotkeyModifiers.Shift) != 0) parts.Add("Shift");
        if ((modifiers & HotkeyModifiers.Win) != 0) parts.Add("Win");
        var name = KeyInterop.KeyFromVirtualKey((int)key).ToString();
        parts.Add(name == "None" ? $"0x{key:X2}" : name);
        return string.Join("+", parts);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Add(ref _captureScopes, -_suspensions);
        _suspensions = 0;
        foreach (var id in _shortcuts.Keys.ToList()) Unregister(id);
        _keyboardHook?.Dispose();
        _keyboardHook = null;
        _heldFallbackKeys.Clear();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    private sealed class Suspension(HotkeyService owner) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            owner.Resume();
        }
    }

    private sealed class Registration : IDisposable
    {
        private readonly HotkeyService _owner;
        private readonly int _id;

        public Registration(HotkeyService owner, int id)
        {
            _owner = owner;
            _id = id;
        }

        public void Dispose() => _owner.Unregister(_id);
    }
}
