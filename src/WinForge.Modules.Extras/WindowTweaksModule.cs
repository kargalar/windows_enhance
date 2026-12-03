using System.Runtime.InteropServices;
using System.Text.Json;
using WinForge.Core;

namespace WinForge.Modules.Extras;

public sealed class WindowTweaksModule : ITweakModule
{
    private const string Desktop = @"Control Panel\Desktop";
    private const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string StateKey = @"Software\WinForge\WindowTweaks";
    private const string BackupValue = "Original";
    private const string KeepSetting = "keep-when-closed";
    private const string MenuDelayValue = "MenuShowDelay";
    private const string TaskbarAnimationsValue = "TaskbarAnimations";
    private const string ShakeValue = "DisallowShaking";
    private const uint SpiGetAnimation = 0x0048;
    private const uint SpiSetAnimation = 0x0049;
    private const uint SpiGetMenuShowDelay = 0x006A;
    private const uint SpiSetMenuShowDelay = 0x006B;
    private const uint SpifUpdateIniFile = 0x01;

    private IModuleContext? _context;
    private OriginalPreferences? _original;
    private readonly SystemParametersHandler _systemParameters;
    private readonly string _registryPrefix;

    internal delegate bool SystemParametersHandler(uint action, uint parameter, IntPtr data, uint flags);

    public WindowTweaksModule() : this(SystemParametersInfo, "") { }

    internal WindowTweaksModule(SystemParametersHandler systemParameters, string registryPrefix)
    {
        _systemParameters = systemParameters;
        _registryPrefix = registryPrefix;
    }

    public string Id => "window-tweaks";
    public string Name => "Arayüz İnce Ayarları";
    public string Category => "Görünüm";
    public string Description => "Pencere animasyonlarını, menü gecikmesini ve Aero Shake'i kapatır.";
    public string? Warning => "Bazı etkilerin uygulanması için oturumu kapatıp açmak gerekebilir.";
    public bool IsActive { get; private set; }
    public bool IsPersistent { get; private set; }

    public IReadOnlyList<SettingDescriptor> Settings { get; } = new[]
    {
        new SettingDescriptor
        {
            Key = "animations",
            Label = "Pencere animasyonlarını kapat",
            Kind = SettingKind.Toggle,
            Default = true
        },
        new SettingDescriptor
        {
            Key = "menu-delay",
            Label = "Menü açılma gecikmesi (ms)",
            Kind = SettingKind.Number,
            Default = 0,
            Min = 0,
            Max = 400
        },
        new SettingDescriptor
        {
            Key = "taskbar-animations",
            Label = "Görev çubuğu animasyonlarını kapat",
            Kind = SettingKind.Toggle,
            Default = true
        },
        new SettingDescriptor
        {
            Key = "shake",
            Label = "Aero Shake'i kapat",
            Kind = SettingKind.Toggle,
            Default = true,
            Description = "Pencereyi sallayınca diğer pencerelerin küçülmesini engeller."
        },
        new SettingDescriptor
        {
            Key = KeepSetting,
            Label = "WinForge kapalıyken ayarları koru",
            Kind = SettingKind.Toggle,
            Default = false,
            Description = "Ayarlar Windows profilinde kalır. Modülü kapatınca önceki değerler geri yüklenir."
        }
    };

    public void Initialize(IModuleContext context) => _context = context;

    public void Activate()
    {
        if (IsActive) return;
        _original = Reg.ReadValue(Key(StateKey), BackupValue) is string stored
            ? JsonSerializer.Deserialize<OriginalPreferences>(stored) ?? throw new InvalidOperationException("Windows ayar yedeği okunamadı.")
            : new(ReadAnimation(), ReadMenuDelay(),
                RegistryPreference.Read(Key(Desktop), MenuDelayValue),
                RegistryPreference.Read(Key(Advanced), TaskbarAnimationsValue),
                RegistryPreference.Read(Key(Advanced), ShakeValue));

        IsActive = true;
        Apply();
        _context?.Log.Info("Arayüz ince ayarları etkin.");
    }

    public void Deactivate()
    {
        if (_original is not { } original) return;

        WriteAnimation(original.Animation);
        WriteMenuDelay(original.MenuDelay);
        original.MenuPreference.Restore(Key(Desktop), MenuDelayValue);
        original.TaskbarAnimations.Restore(Key(Advanced), TaskbarAnimationsValue);
        original.Shake.Restore(Key(Advanced), ShakeValue);
        Reg.DeleteValue(Key(StateKey), BackupValue);
        _original = null;

        Reg.Broadcast("WindowMetrics", "ImmersiveColorSet");
        IsPersistent = false;
        IsActive = false;
    }

    public void Apply()
    {
        if (!IsActive) return;

        var settings = _context!.Settings;
        var keep = settings.GetBool(KeepSetting);
        if (keep && !IsPersistent)
            Reg.WriteString(Key(StateKey), BackupValue, JsonSerializer.Serialize(_original));
        WriteAnimation(settings.GetBool("animations", true) ? 0 : 1);
        WriteMenuDelay((uint)Math.Clamp(settings.GetInt("menu-delay"), 0, 400));
        Reg.WriteDword(Key(Advanced), TaskbarAnimationsValue, settings.GetBool("taskbar-animations", true) ? 0 : 1);
        Reg.WriteDword(Key(Advanced), ShakeValue, settings.GetBool("shake", true) ? 1 : 0);

        Reg.Broadcast("WindowMetrics", "ImmersiveColorSet");
        IsPersistent = keep;
    }

    private string Key(string key) => _registryPrefix + key;

    private uint ReadMenuDelay()
    {
        var buffer = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            Check(_systemParameters(SpiGetMenuShowDelay, 0, buffer, 0));
            return unchecked((uint)Marshal.ReadInt32(buffer));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private void WriteMenuDelay(uint value)
    {
        Check(_systemParameters(SpiSetMenuShowDelay, value, IntPtr.Zero, SpifUpdateIniFile));
        SettingsChangeBroadcaster.BroadcastSystemParameter(SpiSetMenuShowDelay);
    }

    private int ReadAnimation()
    {
        var info = new AnimationInfo { Size = (uint)Marshal.SizeOf<AnimationInfo>() };
        var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<AnimationInfo>());
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            Check(_systemParameters(SpiGetAnimation, info.Size, buffer, 0));
            return Marshal.PtrToStructure<AnimationInfo>(buffer).MinAnimate;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void WriteAnimation(int enabled)
    {
        var info = new AnimationInfo
        {
            Size = (uint)Marshal.SizeOf<AnimationInfo>(),
            MinAnimate = enabled
        };

        var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<AnimationInfo>());
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            Check(_systemParameters(SpiSetAnimation, info.Size, buffer, SpifUpdateIniFile));
            SettingsChangeBroadcaster.BroadcastSystemParameter(SpiSetAnimation);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void Check(bool succeeded)
    {
        if (!succeeded) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Windows arayüz ayarı okunamadı veya uygulanamadı.");
    }

    private sealed record OriginalPreferences(int Animation, uint MenuDelay, RegistryPreference MenuPreference,
        RegistryPreference TaskbarAnimations, RegistryPreference Shake);

    private readonly record struct RegistryPreference(int? Number, string? Text)
    {
        internal static RegistryPreference Read(string key, string name)
        {
            var value = Reg.ReadValue(key, name);
            return new(value as int?, value as string);
        }

        internal void Restore(string key, string name)
        {
            if (Number is { } number) Reg.WriteDword(key, name, number);
            else if (Text is { } text) Reg.WriteString(key, name, text);
            else Reg.DeleteValue(key, name);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AnimationInfo
    {
        public uint Size;
        public int MinAnimate;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, IntPtr data, uint winIni);
}
