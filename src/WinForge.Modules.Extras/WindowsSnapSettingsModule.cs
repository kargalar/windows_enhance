using System.ComponentModel;
using System.Runtime.InteropServices;
using WinForge.Core;

namespace WinForge.Modules.Extras;

public sealed class WindowsSnapSettingsModule : ITweakModule
{
    private const string Keep = "Windows ayarını koru";
    private const string On = "Açık";
    private const string Off = "Kapalı";
    private const string BackupKey = @"Software\WinForge\SnapSettings";
    private static readonly string[] Options = [Keep, On, Off];
    private static readonly (string Key, string Label, uint Get, uint Set)[] Preferences =
    [
        ("arrange", "Windows pencere tutturması", 0x0082, 0x0083),
        ("dock-moving", "Sürüklerken ekran kenarına tuttur", 0x0090, 0x0091),
        ("snap-sizing", "Üst ve alt kenarda dikey büyüt", 0x008E, 0x008F),
        ("drag-maximized", "Büyütülmüş pencereyi sürükleyerek geri yükle", 0x008C, 0x008D)
    ];

    private readonly WindowsProfileSetting<bool>[] _settings;
    private IModuleSettings _config = null!;

    public WindowsSnapSettingsModule() : this(Read, Write, BackupKey) { }

    internal WindowsSnapSettingsModule(Func<uint, bool> read, Action<uint, bool, uint> write, string backupKey) =>
        _settings = Preferences.Select(preference => new WindowsProfileSetting<bool>(
            () => read(preference.Get), (value, flags) => write(preference.Set, value, flags), backupKey, preference.Key)).ToArray();

    public string Id => "windows-snap-settings";
    public string Name => "Windows Pencere Tutturması";
    public string Category => "Pencereler";
    public string Description => "Windows'un kenara tutturma ve büyütülmüş pencereyi sürükleme tercihlerini kullanıcı profiline kaydeder.";
    public string? Warning => null;
    public bool IsActive { get; private set; }
    public bool IsPersistent => true;

    public IReadOnlyList<SettingDescriptor> Settings { get; } = Preferences.Select(preference => new SettingDescriptor
    {
        Key = preference.Key, Label = preference.Label, Kind = SettingKind.Choice, Default = Keep, Options = Options
    }).ToArray();

    public void Initialize(IModuleContext context) => _config = context.Settings;

    public void Activate()
    {
        if (IsActive) return;
        foreach (var setting in _settings) setting.LoadBackup();
        IsActive = true;
        Apply();
    }

    public void Deactivate()
    {
        List<Exception> errors = [];
        foreach (var setting in _settings)
        {
            try { setting.Restore(); }
            catch (Exception error) { errors.Add(error); }
        }
        if (errors.Count > 0) throw new AggregateException(errors);
        IsActive = false;
    }

    public void Apply()
    {
        if (!IsActive) return;
        for (var index = 0; index < Preferences.Length; index++)
        {
            var setting = _settings[index];
            var desired = _config.GetString(Preferences[index].Key, Keep);
            if (desired is not (On or Off))
            {
                setting.Restore();
                continue;
            }
            var current = setting.ChangePersistence(true, setting.Read());
            setting.Apply(current, desired == On);
        }
    }

    private static bool Read(uint action)
    {
        int value = 0;
        if (!ReadParameter(action, 0, ref value, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return value != 0;
    }

    private static void Write(uint action, bool value, uint flags)
    {
        if (!WriteParameter(action, 0, value ? (IntPtr)1 : IntPtr.Zero, flags))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        SettingsChangeBroadcaster.BroadcastSystemParameter(action);
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    private static extern bool ReadParameter(uint action, uint parameter, ref int value, uint flags);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    private static extern bool WriteParameter(uint action, uint parameter, IntPtr value, uint flags);
}
