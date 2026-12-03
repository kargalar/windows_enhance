using System.Globalization;
using WinForge.Core;

namespace WinForge.Modules.Extras;

public sealed class ThemeSwitchModule : ITweakModule, IAsyncTweakModule
{
    private static readonly string[] Targets = { "Uygulamalar + sistem", "Yalnızca uygulamalar", "Yalnızca sistem" };

    private IModuleContext? _context;
    private IDisposable? _hotkey;
    private WindowsThemeSnapshot? _original;
    private bool _scheduled;

    public string Id => "theme-switch";
    public string Name => "Açık / Koyu Tema";
    public string Category => "Görünüm";
    public string Description => "Alt+Shift+L ile Windows'un uygulama ve sistem temasını tek tuşla değiştirir.";
    public string? Warning => null;
    public bool IsActive { get; private set; }
    public bool IsPersistent => _scheduled;

    public IReadOnlyList<SettingDescriptor> Settings { get; } = new[]
    {
        new SettingDescriptor
        {
            Key = "hotkey-enabled",
            Label = "Alt+Shift+L kısayolu etkin",
            Kind = SettingKind.Toggle,
            Default = true
        },
        new SettingDescriptor
        {
            Key = "target",
            Label = "Tema hedefi",
            Kind = SettingKind.Choice,
            Options = Targets,
            Default = Targets[0]
        },
        new SettingDescriptor
        {
            Key = "schedule-enabled",
            Label = "Temayı saate göre değiştir",
            Kind = SettingKind.Toggle,
            Default = false,
            Description = "Yerel saate göre açık ve koyu temayı otomatik uygular."
        },
        new SettingDescriptor
        {
            Key = "light-time",
            Label = "Açık tema saati (HH:mm)",
            Kind = SettingKind.Text,
            Default = "07:00",
            Description = "Bu saatten koyu tema saatine kadar açık tema kullanılır."
        },
        new SettingDescriptor
        {
            Key = "dark-time",
            Label = "Koyu tema saati (HH:mm)",
            Kind = SettingKind.Text,
            Default = "19:00",
            Description = "Açık tema saatinden önceki zaman aralığında koyu tema kullanılır."
        }
    };

    public void Initialize(IModuleContext context) => _context = context;

    public void Activate()
    {
        if (IsActive) return;
        RegisterHotkey();
        _original = WindowsThemeSchedule.CaptureOriginal();
        _scheduled = ApplySchedule();
        IsActive = true;
    }

    public async Task ActivateAsync()
    {
        if (IsActive) return;
        RegisterHotkey();
        _original = await Task.Run(WindowsThemeSchedule.CaptureOriginal);
        _scheduled = await Task.Run(ApplySchedule);
        IsActive = true;
    }

    public void Deactivate()
    {
        if (IsActive && _original is { } original) WindowsThemeSchedule.Remove(original);
        FinishDeactivation();
    }

    public async Task DeactivateAsync()
    {
        if (IsActive && _original is { } original)
        {
            ReleaseHotkey();
            try { await Task.Run(() => WindowsThemeSchedule.Remove(original)); }
            catch
            {
                RegisterHotkey();
                throw;
            }
        }
        FinishDeactivation();
    }

    private void FinishDeactivation()
    {
        _original = null;
        _scheduled = false;
        IsActive = false;
        ReleaseHotkey();
    }

    private void ReleaseHotkey()
    {
        _hotkey?.Dispose();
        _hotkey = null;
    }

    public void Apply()
    {
        if (!IsActive) return;
        RegisterHotkey();
        _scheduled = ApplySchedule();
    }

    public async Task ApplyAsync()
    {
        if (!IsActive) return;
        ReleaseHotkey();
        try { _scheduled = await Task.Run(ApplySchedule); }
        finally { RegisterHotkey(); }
    }

    private void RegisterHotkey()
    {
        ReleaseHotkey();
        var context = _context ?? throw new InvalidOperationException("Modül başlatılmadı.");
        if (!context.Settings.GetBool("hotkey-enabled", true)) return;

        _hotkey = context.Hotkeys.Register(HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x4C /* L */, Toggle);
        context.Log.Info("Tema değiştirme kısayolu kaydedildi (Alt+Shift+L).");
    }

    private void Toggle()
    {
        if (!IsActive) return;
        var light = WindowsThemeSchedule.Toggle(ReadTarget());
        _context?.Notify(light ? "Açık tema" : "Koyu tema");
    }

    private bool ApplySchedule()
    {
        var settings = _context!.Settings;
        if (!settings.GetBool("schedule-enabled", false))
        {
            WindowsThemeSchedule.Remove();
            return false;
        }
        var lightStart = ReadScheduleTime(settings.GetString("light-time", "07:00"), new TimeOnly(7, 0), "light-time");
        var darkStart = ReadScheduleTime(settings.GetString("dark-time", "19:00"), new TimeOnly(19, 0), "dark-time");
        WindowsThemeSchedule.Install(new WindowsThemePlan(lightStart, darkStart, ReadTarget()), _original!.Value);
        return true;
    }

    private TimeOnly ReadScheduleTime(string value, TimeOnly fallback, string settingKey)
    {
        var time = ParseScheduleTime(value);
        if (time.HasValue) return time.Value;

        _context?.Log.Error($"{settingKey} değeri HH:mm biçiminde değil; {fallback:HH:mm} kullanılıyor.");
        return fallback;
    }

    internal static TimeOnly? ParseScheduleTime(string value) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : null;

    internal static bool IsLightPeriod(TimeOnly now, TimeOnly lightStart, TimeOnly darkStart) =>
        new WindowsThemePlan(lightStart, darkStart, WindowsThemeTarget.AppsAndSystem).IsLightAt(now);

    private WindowsThemeTarget ReadTarget()
    {
        var target = _context?.Settings.GetString("target", Targets[0]) ?? Targets[0];
        if (string.Equals(target, Targets[1], StringComparison.CurrentCultureIgnoreCase)) return WindowsThemeTarget.Apps;
        if (string.Equals(target, Targets[2], StringComparison.CurrentCultureIgnoreCase)) return WindowsThemeTarget.System;
        return WindowsThemeTarget.AppsAndSystem;
    }
}
