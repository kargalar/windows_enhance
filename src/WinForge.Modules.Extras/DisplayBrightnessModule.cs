using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Threading;
using WinForge.Core;

namespace WinForge.Modules.Extras;

public sealed class DisplayBrightnessModule : ITweakModule
{
    private const string DefaultDimBrightnessHotkey = "Ctrl+Alt+F11";
    private const string DefaultBrightenBrightnessHotkey = "Ctrl+Alt+F12";
    private IModuleContext? _context;
    private DisplayBrightnessWindow? _window;
    private DispatcherTimer? _scheduleTimer;
    private volatile Dispatcher? _dispatcher;
    private IDisposable? _dimBrightnessHotkey;
    private IDisposable? _brightenBrightnessHotkey;
    private GlobalMouseHook? _brightnessMouseHook;
    private volatile DisplayBrightnessWorker? _brightnessWorker;
    private volatile bool _shortcutsRegistered;
    private int _shortcutStep;
    private int _overlayRevision;
    private long _overlayRequestVersion;
    private readonly Dictionary<string, (long Version, int Value)> _overlayRequests = new(StringComparer.OrdinalIgnoreCase);
    private int? _lastScheduledBrightness;
    private bool _scheduleApplying;

    public string Id => "display-brightness";
    public string Name => "Power Display · Ekran Denetimi";
    public string Category => "Sistem";
    public string Description => "Dahili panel parlaklığını Windows WMI ile, harici ekran parlaklığı, kontrast, monitör sesi, giriş kaynağı ve renk ön ayarlarını DDC/CI ile yönetin.";
    public string? Warning => "Harici ekranlarda monitör menüsünden DDC/CI açık olmalıdır. Yalnızca yetenek bildirgesinde sunulan VCP kontrolleri gösterilir; üretici DDC/CI uyumsuzluğu bazı donanım sonuçlarını etkileyebilir. Renk ön ayarı monitör renklerini değiştirebilir.";
    public bool IsActive { get; private set; }

    public IReadOnlyList<SettingDescriptor> Settings { get; }

    public DisplayBrightnessModule()
    {
        Settings = new[]
        {
            new SettingDescriptor
            {
                Key = "open-panel",
                Label = "Power Display panelini aç",
                Kind = SettingKind.Action,
                Description = "Uyumlu harici ekranların desteklenen DDC/CI denetimlerini gösterir.",
                Execute = OpenPanel
            },
            new SettingDescriptor
            {
                Key = "brightness-schedule-enabled",
                Label = "Zamanlanmış parlaklık etkin",
                Kind = SettingKind.Toggle,
                Default = false,
                Description = "Gündüz ve gece başlangıç saatlerinde desteklenen ekran parlaklığını panel kapalıyken de uygular."
            },
            new SettingDescriptor
            {
                Key = "day-start-time",
                Label = "Gündüz başlangıcı (SS:dd)",
                Kind = SettingKind.Text,
                Default = "07:00",
                Description = "Yerel saatle gündüz parlaklık döneminin başlangıcı."
            },
            new SettingDescriptor
            {
                Key = "day-brightness",
                Label = "Gündüz parlaklığı (%)",
                Kind = SettingKind.Number,
                Default = 75,
                Min = 0,
                Max = 100
            },
            new SettingDescriptor
            {
                Key = "night-start-time",
                Label = "Gece başlangıcı (SS:dd)",
                Kind = SettingKind.Text,
                Default = "20:00",
                Description = "Yerel saatle gece parlaklık döneminin başlangıcı."
            },
            new SettingDescriptor
            {
                Key = "night-brightness",
                Label = "Gece parlaklığı (%)",
                Kind = SettingKind.Number,
                Default = 35,
                Min = 0,
                Max = 100
            },
            new SettingDescriptor
            {
                Key = "brightness-hotkeys-enabled",
                Label = "Tüm ekranlar için parlaklık kısayolları",
                Kind = SettingKind.Toggle,
                Default = false,
                Description = "Ctrl+Alt+F11 parlaklığı azaltır, Ctrl+Alt+F12 artırır. Desteklenen tüm ekranlar kendi mevcut seviyelerine göre ayarlanır."
            },
            new SettingDescriptor
            {
                Key = "brightness-hotkey-step",
                Label = "Kısayol adımı (%)",
                Kind = SettingKind.Number,
                Default = 5,
                Min = 1,
                Max = 20,
                Description = "Her kısayol basışında uygulanacak parlaklık değişimi."
            },
            new SettingDescriptor
            {
                Key = "brightness-dim-hotkey",
                Label = "Parlaklığı azaltma kısayolu",
                Kind = SettingKind.Text,
                Default = DefaultDimBrightnessHotkey,
                Description = "Örnek: Ctrl+Alt+F11 veya Ctrl+Alt+MouseWheelDown. Ctrl, Alt, Shift ya da Win kullanın."
            },
            new SettingDescriptor
            {
                Key = "brightness-brighten-hotkey",
                Label = "Parlaklığı artırma kısayolu",
                Kind = SettingKind.Text,
                Default = DefaultBrightenBrightnessHotkey,
                Description = "Örnek: Ctrl+Alt+F12 veya Ctrl+Alt+MouseWheelUp. Azaltma kısayolundan farklı olmalıdır."
            }
        };
    }

    public void Initialize(IModuleContext context) => _context = context;

    public void Activate()
    {
        IsActive = true;
        var dispatcher = Dispatcher.CurrentDispatcher;
        _dispatcher = dispatcher;
        _brightnessWorker = new DisplayBrightnessWorker(
            (worker, result) => dispatcher.InvokeAsync(() => OnBrightnessResult(worker, result)),
            error => _context?.Log.Error("Ekran parlaklığı denetimleri hazırlanamadı.", error),
            DisplayBrightnessSession.DiscoverBrightnessOnly);
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.TimeChanged += OnTimeChanged;
        RegisterBrightnessHotkeys();
        RefreshSchedule();
    }

    public void Deactivate()
    {
        IsActive = false;
        _dispatcher = null;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.TimeChanged -= OnTimeChanged;
        _scheduleTimer?.Stop();
        _scheduleTimer = null;
        _lastScheduledBrightness = null;
        ReleaseBrightnessHotkeys();
        _shortcutsRegistered = false;
        var worker = _brightnessWorker;
        _brightnessWorker = null;
        worker?.Dispose();
        _scheduleApplying = false;
        _overlayRequests.Clear();
        _window?.Close();
        _window = null;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _brightnessWorker?.Invalidate(prepare: false);
        QueueScheduleRefresh(displayChanged: true);
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
        _brightnessWorker?.Invalidate(prepare: false);
        QueueScheduleRefresh();
    }

    private void OnTimeChanged(object? sender, EventArgs e) => QueueScheduleRefresh();

    private void QueueScheduleRefresh(bool displayChanged = false) => _dispatcher?.InvokeAsync(() =>
    {
        if (displayChanged) _lastScheduledBrightness = null;
        RefreshSchedule();
    }, DispatcherPriority.Background);

    public void Apply()
    {
        _lastScheduledBrightness = null;
        if (IsActive)
        {
            RegisterBrightnessHotkeys();
            RefreshSchedule();
        }
    }

    private void RegisterBrightnessHotkeys()
    {
        var wasRegistered = _shortcutsRegistered;
        _shortcutsRegistered = false;
        ReleaseBrightnessHotkeys();
        if (_context?.Settings.GetBool("brightness-hotkeys-enabled", false) != true)
        {
            if (wasRegistered) _brightnessWorker?.Invalidate(prepare: false, discardShortcutSteps: true);
            return;
        }

        _shortcutStep = Math.Clamp(_context.Settings.GetInt("brightness-hotkey-step", 5), 1, 20);
        try
        {
            var dimHotkey = ParseBrightnessHotkey(_context.Settings.GetString("brightness-dim-hotkey", DefaultDimBrightnessHotkey));
            var brightenHotkey = ParseBrightnessHotkey(_context.Settings.GetString("brightness-brighten-hotkey", DefaultBrightenBrightnessHotkey));
            if (dimHotkey == brightenHotkey)
                throw new FormatException("Parlaklığı artırma ve azaltma kısayolları farklı olmalıdır.");

            RegisterBrightnessShortcut(dimHotkey, -1);
            RegisterBrightnessShortcut(brightenHotkey, 1);
            if (dimHotkey.WheelDirection != 0 || brightenHotkey.WheelDirection != 0)
            {
                var mouseHook = new GlobalMouseHook();
                var dispatcher = _dispatcher!;
                // A matching wheel event must never wait for the brightness worker's queue lock.
                void QueueWheelAdjustment(int direction) => dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (ReferenceEquals(_brightnessMouseHook, mouseHook)) QueueBrightnessAdjustment(direction);
                }));
                mouseHook.EventFilter = input => _shortcutsRegistered &&
                    HandleBrightnessWheel(input, GetPressedHotkeyModifiers(), dimHotkey, brightenHotkey, QueueWheelAdjustment);
                _brightnessMouseHook = mouseHook;
                mouseHook.Install(allowFullscreen: true, Native.WM_MOUSEWHEEL);
            }
            _shortcutsRegistered = true;
        }
        catch (Exception exception)
        {
            ReleaseBrightnessHotkeys();
            if (wasRegistered) _brightnessWorker?.Invalidate(prepare: false, discardShortcutSteps: true);
            _context.Log.Error("Power Display parlaklık kısayolları kaydedilemedi.", exception);
            _context.Notify($"Power Display parlaklık kısayolları kaydedilemedi: {exception.Message}");
        }
    }

    private void RegisterBrightnessShortcut((uint Modifiers, uint VirtualKey, int WheelDirection) shortcut, int direction)
    {
        if (shortcut.WheelDirection != 0) return;
        var registration = _context!.Hotkeys.Register(shortcut.Modifiers, shortcut.VirtualKey,
            () => QueueBrightnessAdjustment(direction));
        if (direction < 0) _dimBrightnessHotkey = registration;
        else _brightenBrightnessHotkey = registration;
    }

    internal static bool HandleBrightnessWheel(GlobalMouseHook.Input input, uint modifiers,
        (uint Modifiers, uint VirtualKey, int WheelDirection) dimShortcut,
        (uint Modifiers, uint VirtualKey, int WheelDirection) brightenShortcut, Action<int> adjust)
    {
        if (HotkeyService.IsCapturing || input.Message != Native.WM_MOUSEWHEEL || input.WheelDelta == 0) return false;
        var wheelDirection = Math.Sign(input.WheelDelta);

        if (dimShortcut.WheelDirection == wheelDirection && dimShortcut.Modifiers == modifiers)
            adjust(-1);
        else if (brightenShortcut.WheelDirection == wheelDirection && brightenShortcut.Modifiers == modifiers)
            adjust(1);
        else return false;
        return true;
    }

    private static uint GetPressedHotkeyModifiers()
    {
        uint modifiers = 0;
        if (IsKeyDown(0x11)) modifiers |= HotkeyModifiers.Control;
        if (IsKeyDown(0x12)) modifiers |= HotkeyModifiers.Alt;
        if (IsKeyDown(0x10)) modifiers |= HotkeyModifiers.Shift;
        if (IsKeyDown(0x5B) || IsKeyDown(0x5C)) modifiers |= HotkeyModifiers.Win;
        return modifiers;
    }

    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    internal static (uint Modifiers, uint VirtualKey, int WheelDirection) ParseBrightnessHotkey(string value)
    {
        var parts = value.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts.Any(string.IsNullOrWhiteSpace))
            throw new FormatException("Kısayolu Ctrl+Alt+F11 biçiminde yazın.");

        uint modifiers = 0;
        for (var index = 0; index < parts.Length - 1; index++)
        {
            var modifier = parts[index].ToLowerInvariant() switch
            {
                "ctrl" or "control" => HotkeyModifiers.Control,
                "alt" => HotkeyModifiers.Alt,
                "shift" => HotkeyModifiers.Shift,
                "win" or "windows" => HotkeyModifiers.Win,
                _ => throw new FormatException($"'{parts[index]}' tanınan bir kısayol değiştiricisi değil.")
            };
            if ((modifiers & modifier) != 0)
                throw new FormatException("Kısayolda aynı değiştiriciyi birden fazla yazmayın.");
            modifiers |= modifier;
        }

        var wheelDirection = parts[^1].ToLowerInvariant() switch
        {
            "mousewheelup" or "wheelup" => 1,
            "mousewheeldown" or "wheeldown" => -1,
            _ => 0
        };
        if (wheelDirection != 0) return (modifiers, 0, wheelDirection);

        if (!Enum.TryParse<Key>(parts[^1], true, out var key) ||
            key is Key.None or Key.DeadCharProcessed or Key.ImeProcessed or Key.System or Key.LeftCtrl or Key.RightCtrl or
                Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            throw new FormatException($"'{parts[^1]}' geçerli bir işlem tuşu değil.");

        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey is < 1 or > 254)
            throw new FormatException($"'{parts[^1]}' eşlenebilir bir tuş değil.");
        return (modifiers, (uint)virtualKey, 0);
    }

    private void ReleaseBrightnessHotkeys()
    {
        _dimBrightnessHotkey?.Dispose();
        _dimBrightnessHotkey = null;
        _brightenBrightnessHotkey?.Dispose();
        _brightenBrightnessHotkey = null;
        _brightnessMouseHook?.Dispose();
        _brightnessMouseHook = null;
    }

    private void QueueBrightnessAdjustment(int direction)
    {
        if (_shortcutsRegistered)
            _brightnessWorker?.Adjust(_shortcutStep * direction);
    }

    private void OnBrightnessResult(DisplayBrightnessWorker worker, DisplayBrightnessWorker.Result result)
    {
        if (!ReferenceEquals(_brightnessWorker, worker)) return;
        if (result.Request.IsSchedule)
        {
            _scheduleApplying = false;
            var applied = false;
            if (result.Error is { } scheduleError)
                _context?.Log.Error("Power Display zamanlanmış parlaklığı uygulanamadı.", scheduleError);
            else if (worker.IsCurrent(result.Revision))
            {
                applied = result.Applied > 0 || result.Supported == 0;
                if (applied) _lastScheduledBrightness = result.Request.Percent;
                if (result.Failed > 0)
                    _context?.Log.Error($"Power Display zamanlanmış parlaklığı {result.Applied}/{result.Supported} ekrana uygulandı, {result.Failed} hata oluştu.");
            }
            RefreshSchedule(applied ? null : result.Request.Percent);
            return;
        }

        if (!worker.IsCurrent(result.Revision) || _context is not IDisplayBrightnessOverlayContext overlay) return;
        if (_overlayRevision != result.Revision)
        {
            _overlayRequests.Clear();
            _overlayRevision = result.Revision;
        }
        var monitorId = result.Request.MonitorId;
        if (monitorId is not null)
        {
            if (_overlayRequests.GetValueOrDefault(monitorId).Version != result.Request.Version) return;
            _overlayRequests.Remove(monitorId);
        }

        string? status = null;
        if (result.Error is { } error)
        {
            _context.Log.Error("Power Display parlaklığı uygulanamadı.", error);
            status = "Ekran parlaklığı değiştirilemedi.";
            if (monitorId is not null)
            {
                _context.Notify(status);
                return;
            }
        }
        else if (monitorId is not null)
        {
            if (result.Failed > 0) status = "Parlaklık değiştirilemedi.";
        }
        else if (result.Supported == 0)
            status = "Parlaklık denetimi desteklenmiyor.";
        else if (result.Connected > 1 || result.Supported > 1 || result.Failed > 0)
        {
            var total = Math.Max(result.Connected, result.Supported);
            status = $"{result.Applied}/{total} monitöre uygulandı";
            if (result.Failed > 0) status += $" · {result.Failed} hata";
            if (total > result.Supported)
                status += $" · {total - result.Supported} monitörde denetim bulunamadı";
        }

        // Keep a slider's optimistic value until its own latest write has completed.
        var monitors = result.Monitors.Select(monitor => _overlayRequests.TryGetValue(monitor.Id, out var pending)
            ? monitor with { Percent = pending.Value } : monitor).ToArray();
        overlay.ShowDisplayBrightness(result.Percent ?? 0, "all-displays", status: status, monitors: monitors,
            onMonitorBrightnessChanged: (id, value) =>
            {
                if (!ReferenceEquals(_brightnessWorker, worker) || !worker.IsCurrent(result.Revision)) return;
                var version = ++_overlayRequestVersion;
                _overlayRequests[id] = (version, value);
                worker.Set(id, value, result.Revision, version);
            });
    }

    private void RefreshSchedule(int? failedTarget = null)
    {
        _scheduleTimer?.Stop();
        var settings = _context?.Settings;
        var worker = _brightnessWorker;
        if (worker is null || settings?.GetBool("brightness-schedule-enabled", false) != true) return;
        var now = DateTime.Now;
        if (!DisplayBrightnessSchedule.TryGetPlan(now,
                settings.GetString("day-start-time", "07:00"), settings.GetInt("day-brightness", 75),
                settings.GetString("night-start-time", "20:00"), settings.GetInt("night-brightness", 35),
                out var target, out var nextChange))
        {
            _context?.Log.Error("Power Display zamanlanmış parlaklığı uygulanmadı: saatler SS:dd biçiminde olmalıdır.");
            return;
        }

        if (!_scheduleApplying && _lastScheduledBrightness != target)
        {
            if (failedTarget == target)
            {
                var retry = now.AddMinutes(1);
                if (nextChange is null || retry < nextChange) nextChange = retry;
            }
            else
            {
                _scheduleApplying = true;
                worker.Set(null, target);
            }
        }

        if (nextChange is not { } next) return;
        if (_scheduleTimer is null)
        {
            _scheduleTimer = new DispatcherTimer(DispatcherPriority.Background);
            _scheduleTimer.Tick += (_, _) => RefreshSchedule();
        }
        var elapsedUntilNext = next.ToUniversalTime() - now.ToUniversalTime();
        _scheduleTimer.Interval = elapsedUntilNext > TimeSpan.Zero ? elapsedUntilNext : next - now;
        _scheduleTimer.Start();
    }

    private void OpenPanel()
    {
        try
        {
            var featureUi = (_context as IFeatureUiContext)?.FeatureUi
                ?? throw new InvalidOperationException("React arayüz altyapısı kullanılamıyor.");
            if (_window is null || !_window.IsVisible)
                _window = new DisplayBrightnessWindow(_context?.Settings, featureUi,
                    () => _brightnessWorker?.Invalidate(prepare: false));
            else
                _window.Show();
        }
        catch (Exception exception)
        {
            _context?.Log.Error("Ekran parlaklığı paneli açılamadı.", exception);
            _context?.Notify("Ekran parlaklığı paneli açılamadı: " + exception.Message);
        }
    }
}
