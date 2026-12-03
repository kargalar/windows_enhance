using System.Runtime.InteropServices;
using WinForge.Core;

namespace WinForge.Modules.Extras;

public sealed class MouseTweaksModule : ITweakModule
{
    private const uint SpiGetMouse = 0x0003;
    private const uint SpiSetMouse = 0x0004;
    private const uint SpiSetDoubleClickTime = 0x0020;
    private const uint SpiGetWheelScrollLines = 0x0068;
    private const uint SpiSetWheelScrollLines = 0x0069;
    private const uint SpiGetMouseSonar = 0x101C;
    private const uint SpiSetMouseSonar = 0x101D;
    private const string KeepSetting = "keep-when-closed";
    private const string StateKey = @"Software\WinForge\MouseTweaks";
    private IModuleContext? _context;
    private readonly SystemParametersHandler _systemParameters;
    private readonly WindowsProfileSetting<MouseParameters> _mouse;
    private readonly WindowsProfileSetting<int> _wheel;
    private readonly WindowsProfileSetting<int> _doubleClick;
    private readonly WindowsProfileSetting<bool> _pointerLocator;

    internal delegate bool SystemParametersHandler(uint action, uint parameter, IntPtr data, uint flags);

    public MouseTweaksModule() : this(ApplySystemParameter, GetDoubleClickTime, StateKey) { }

    internal MouseTweaksModule(SystemParametersHandler systemParameters, Func<uint> readDoubleClickTime, string stateKey)
    {
        _systemParameters = systemParameters;
        _mouse = new(ReadMouse, WriteMouse, stateKey, "Acceleration");
        _wheel = new(() => ReadInt(SpiGetWheelScrollLines), (value, flags) => WriteInt(SpiSetWheelScrollLines, value, flags), stateKey, "Wheel");
        _doubleClick = new(() => checked((int)readDoubleClickTime()), (value, flags) => WriteInt(SpiSetDoubleClickTime, value, flags), stateKey, "DoubleClick");
        _pointerLocator = new(() => ReadInt(SpiGetMouseSonar) != 0,
            (value, flags) => Check(_systemParameters(SpiSetMouseSonar, 0, value ? (IntPtr)1 : IntPtr.Zero, flags)), stateKey, "PointerLocator");
    }

    public string Id => "mouse-settings";
    public string Name => "Fare Ayarları";
    public string Category => "Fare";
    public string Description => "Windows profilinde fare hızlandırmasını, kaydırmayı ve çift tıklama hızını yönetir.";
    public string? Warning => null;
    public bool IsActive { get; private set; }
    public bool IsPersistent => IsActive && _context!.Settings.GetBool(KeepSetting, true);

    public IReadOnlyList<SettingDescriptor> Settings { get; } = new[]
    {
        new SettingDescriptor
        {
            Key = "acceleration",
            Label = "Fare hızlandırmasını kapat",
            Kind = SettingKind.Toggle,
            Default = true,
            Description = "İşaretçinin hızı hareket mesafesiyle orantılı olur; oyunlarda daha öngörülebilir."
        },
        new SettingDescriptor
        {
            Key = "scroll-lines",
            Label = "Tekerlek kaydırma satırı",
            Kind = SettingKind.Number,
            Default = 3,
            Min = 1,
            Max = 10
        },
        new SettingDescriptor
        {
            Key = "double-click",
            Label = "Çift tık hızı (ms)",
            Kind = SettingKind.Number,
            Default = 500,
            Min = 200,
            Max = 900,
            Description = "Düşük değer daha hızlı çift tıklama gerektirir."
        },
        new SettingDescriptor
        {
            Key = "pointer-locator",
            Label = "Ctrl ile fare işaretçisini bul",
            Kind = SettingKind.Choice,
            Default = "Windows ayarını koru",
            Options = ["Windows ayarını koru", "Açık", "Kapalı"],
            Description = "Ctrl tuşunu bırakınca Windows işaretçinin çevresini kısa süre vurgular."
        },
        new SettingDescriptor
        {
            Key = KeepSetting,
            Label = "WinForge kapalıyken ayarları koru",
            Kind = SettingKind.Toggle,
            Default = true,
            Description = "Fare ayarları Windows profilinde kalır. Fare ayarlarını kapatınca önceki değerler geri yüklenir."
        }
    };

    public void Initialize(IModuleContext context) => _context = context;

    public void Activate()
    {
        if (IsActive) return;
        _mouse.LoadBackup();
        _wheel.LoadBackup();
        _doubleClick.LoadBackup();
        _pointerLocator.LoadBackup();
        var mouse = _mouse.Read();
        var wheel = _wheel.Read();
        var doubleClick = _doubleClick.Read();

        var settings = _context!.Settings;
        if (settings.GetString("scroll-lines").Length == 0) settings.Set("scroll-lines", wheel);
        if (settings.GetString("double-click").Length == 0) settings.Set("double-click", doubleClick);
        if (settings.GetString("acceleration").Length == 0)
            settings.Set("acceleration", mouse.Acceleration == 0);

        IsActive = true;
        Apply(settings.GetBool(KeepSetting, true), mouse, wheel, doubleClick);
        _context?.Log.Info("Fare ayarları etkin.");
    }

    public void Deactivate()
    {
        List<Exception>? errors = null;
        foreach (var restore in new Action[] { _mouse.Restore, _wheel.Restore, _doubleClick.Restore, _pointerLocator.Restore })
        {
            try { restore(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is not null) throw new AggregateException(errors);
        IsActive = false;
    }

    public void Shutdown()
    {
        if (IsPersistent) IsActive = false;
        else Deactivate();
    }

    public void Apply()
    {
        if (!IsActive) return;
        var settings = _context!.Settings;
        Apply(settings.GetBool(KeepSetting, true), _mouse.Read(), _wheel.Read(), _doubleClick.Read());
    }

    private void Apply(bool keep, MouseParameters mouse, int wheel, int doubleClick)
    {
        var settings = _context!.Settings;
        mouse = _mouse.ChangePersistence(keep, mouse);
        wheel = _wheel.ChangePersistence(keep, wheel);
        doubleClick = _doubleClick.ChangePersistence(keep, doubleClick);
        if (settings.GetBool("acceleration", mouse.Acceleration == 0))
            _mouse.Apply(mouse, mouse with { Acceleration = 0 });
        else
            _mouse.Restore(mouse);
        ApplyNumber(_wheel, wheel, settings.GetInt("scroll-lines", wheel), 1, 10);
        ApplyNumber(_doubleClick, doubleClick, settings.GetInt("double-click", doubleClick), 200, 900);
        var locator = settings.GetString("pointer-locator");
        if (locator is "Açık" or "Kapalı")
        {
            var current = _pointerLocator.ChangePersistence(keep, _pointerLocator.Read());
            _pointerLocator.Apply(current, locator == "Açık");
        }
        else _pointerLocator.Restore();
    }

    private static void ApplyNumber(WindowsProfileSetting<int> setting, int current, int requested, int min, int max)
    {
        if (requested == current) return;
        // The Windows baseline can be outside the range offered by WinForge, e.g. page scrolling.
        var desired = setting.Baseline == requested ? requested : Math.Clamp(requested, min, max);
        setting.Apply(current, desired);
    }

    private readonly record struct MouseParameters(int Threshold1, int Threshold2, int Acceleration);

    private MouseParameters ReadMouse()
    {
        var values = new int[3];
        var handle = GCHandle.Alloc(values, GCHandleType.Pinned);
        try
        {
            Check(_systemParameters(SpiGetMouse, 0, handle.AddrOfPinnedObject(), 0));
            return new(values[0], values[1], values[2]);
        }
        finally
        {
            handle.Free();
        }
    }

    private void WriteMouse(MouseParameters mouse, uint flags)
    {
        int[] values = [mouse.Threshold1, mouse.Threshold2, mouse.Acceleration];
        var handle = GCHandle.Alloc(values, GCHandleType.Pinned);
        try
        {
            Check(_systemParameters(SpiSetMouse, 0, handle.AddrOfPinnedObject(), flags));
        }
        finally
        {
            handle.Free();
        }
    }

    private int ReadInt(uint action)
    {
        var buffer = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Check(_systemParameters(action, 0, buffer, 0));
            return Marshal.ReadInt32(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void WriteInt(uint action, int value, uint flags) =>
        Check(_systemParameters(action, unchecked((uint)value), IntPtr.Zero, flags));

    private static bool ApplySystemParameter(uint action, uint parameter, IntPtr data, uint flags)
    {
        if (!SystemParametersInfo(action, parameter, data, flags)) return false;
        if (action is SpiSetMouse or SpiSetWheelScrollLines or SpiSetDoubleClickTime or SpiSetMouseSonar)
            SettingsChangeBroadcaster.BroadcastSystemParameter(action);
        return true;
    }

    private static void Check(bool succeeded)
    {
        if (!succeeded) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Windows fare ayarı okunamadı veya uygulanamadı.");
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, IntPtr data, uint winIni);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();
}
