using System.Diagnostics;
using Microsoft.Win32;
using WinForge.Core;

namespace WinForge.Modules.Taskbar;

public sealed class WindowsTaskbarSettingsModule : ITweakModule
{
    private const string AdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string InternationalKey = @"Control Panel\International";
    private const string SearchKey = @"Software\Microsoft\Windows\CurrentVersion\Search";
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string ExplorerKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string BackupKey = @"Software\WinForge\TaskbarSettings\Original";

    private const string OriginalSecondsKey = "__original-show-seconds";
    private const string OriginalFormatKey = "__original-short-time";
    private const string OriginalSearchKey = "__original-search";
    private const string OriginalTaskViewKey = "__original-taskview";
    private const string OriginalWidgetsKey = "__original-widgets";
    private const string OriginalCopilotKey = "__original-copilot";
    private const string OriginalCombineKey = "__original-combine";
    private const string OriginalAlignKey = "__original-align";
    private const string OriginalEndTaskKey = "__original-end-task";
    private const string OriginalIconSizeKey = "__original-icon-size";
    private const string OriginalTransparencyKey = "__original-transparency";
    private const string OriginalAccentTaskbarKey = "__original-accent-taskbar";
    private const string OriginalAutoTrayKey = "__original-auto-tray";

    private static readonly string[] SearchOptions = { "Gizli", "Simge", "Kutu", "Simge ve etiket" };
    private static readonly string[] CombineOptions = { "Birleştir", "Dolduğunda birleştir", "Asla birleştir" };
    private static readonly string[] IconSizeOptions = { "Küçük", "Orta", "Büyük" };
    private static readonly string[] AlignOptions = { "Orta", "Sol" };

    private IModuleContext? _context;

    public string Id => "windows-taskbar-settings";
    public string Name => "Windows Görev Çubuğu Ayarları";
    public string Category => "Taskbar";
    public string Description => "Windows'un görev çubuğu düğmelerini, birleştirmeyi, hizayı ve saat tercihlerini yönetir.";
    public string? Warning => "Bazı ayarlar Windows sürümüne göre değişir.";
    public bool IsActive { get; private set; }
    public bool IsPersistent => true;

    public IReadOnlyList<SettingDescriptor> Settings { get; } = new[]
    {
        new SettingDescriptor
        {
            Key = "open-windows-taskbar-settings", Label = "Windows görev çubuğu ayarlarını aç", Kind = SettingKind.Action,
            Execute = () => { using var settings = Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true }); }
        },
        new SettingDescriptor
        {
            Key = "clock-seconds",
            Label = "Saatte saniyeleri göster",
            Kind = SettingKind.Toggle,
            Default = false,
            Section = "Saat"
        },
        new SettingDescriptor
        {
            Key = "clock-format",
            Label = "Özel saat biçimi",
            Kind = SettingKind.Text,
            Default = "",
            Section = "Saat",
            Description = "Örn: HH:mm:ss dddd. Boş bırakılırsa Windows varsayılanı kullanılır. Bu ayar diğer uygulamaların saat biçimini de etkiler."
        },
        new SettingDescriptor
        {
            Key = "search-mode",
            Label = "Arama kutusu",
            Kind = SettingKind.Choice,
            Options = SearchOptions,
            Default = "Gizli",
            Section = "Görünürlük",
            Description = "Arama kutusunun taskbar'da görünüp görünmeyeceğini ve biçimini seçer."
        },
        new SettingDescriptor
        {
            Key = "taskview",
            Label = "Görev görünümü düğmesi",
            Kind = SettingKind.Toggle,
            Default = false,
            Section = "Görünürlük",
            Description = "Taskbar'da görev görünümü simgesini gösterir."
        },
        new SettingDescriptor
        {
            Key = "widgets",
            Label = "Widget'lar düğmesi",
            Kind = SettingKind.Toggle,
            Default = true,
            Section = "Görünürlük",
            Description = "Taskbar'da hava durumu/widget düğmesini gösterir."
        },
        new SettingDescriptor
        {
            Key = "copilot",
            Label = "Copilot düğmesi",
            Kind = SettingKind.Toggle,
            Default = false,
            Section = "Görünürlük",
            Description = "Taskbar'da Copilot düğmesini gösterir."
        },
        new SettingDescriptor
        {
            Key = "combine-mode",
            Label = "Pencere düğmelerini birleştirme",
            Kind = SettingKind.Choice,
            Options = CombineOptions,
            Default = "Birleştir",
            Section = "Pencere düğmeleri",
            Description = "Aynı uygulamanın pencerelerinin taskbar'da tek düğmede toplanmasını kontrol eder."
        },
        new SettingDescriptor
        {
            Key = "align",
            Label = "Görev çubuğu hizası",
            Kind = SettingKind.Choice,
            Options = AlignOptions,
            Default = "Orta",
            Section = "Yerleşim",
            Description = "Windows 11'de görev çubuğu düğmelerini ortalar veya sola yaslar."
        },
        new SettingDescriptor
        {
            Key = "icon-size",
            Label = "Görev çubuğu simge boyutu",
            Kind = SettingKind.Choice,
            Options = IconSizeOptions,
            Default = "Orta",
            Section = "Görünüm",
            Description = "Windows'un eski simge boyutu ayarıdır; bazı Windows 11 sürümlerinde uygulanmaz."
        },
        new SettingDescriptor
        {
            Key = "transparency",
            Label = "Görev çubuğu saydamlığı",
            Kind = SettingKind.Toggle,
            Default = true,
            Section = "Görünüm",
            Description = "Windows saydamlık efektlerini açar veya kapatır."
        },
        new SettingDescriptor
        {
            Key = "accent-taskbar",
            Label = "Vurgu rengini görev çubuğunda kullan",
            Kind = SettingKind.Toggle,
            Default = false,
            Section = "Görünüm",
            Description = "Windows vurgu rengini görev çubuğu ve Başlat menüsünde gösterir."
        },
        new SettingDescriptor
        {
            Key = "show-all-tray",
            Label = "Tüm sistem simgelerini göster",
            Kind = SettingKind.Toggle,
            Default = false,
            Section = "Görünüm",
            Description = "Bildirim alanındaki gizli uygulama simgelerini gösterir. Windows 11'de tek tek seçim için bu paneldeki Bildirim alanı bölümünü kullanın."
        },
        new SettingDescriptor
        {
            Key = "end-task",
            Label = "Görev çubuğunda 'Görevi sonlandır'",
            Kind = SettingKind.Toggle,
            Default = false,
            Section = "Yerleşim",
            Description = "Görev çubuğu düğmesine sağ tıklayınca uygulamayı kapatma seçeneği gösterir."
        }
    };

    public void Initialize(IModuleContext context) => _context = context;

    public void Activate()
    {
        if (IsActive) return;
        SyncFromRegistry();
        CaptureOriginals();
        IsActive = true;
        Apply();
    }

    public void Deactivate()
    {
        RestoreClock();
        RestoreVisibility();
        RestoreAppearance();
        BroadcastSettingChange();
        IsActive = false;
    }

    public void Apply()
    {
        if (!IsActive) return;
        ApplyClock();
        ApplyVisibility();
        ApplyAppearance();
        BroadcastSettingChange();
    }


    private void ApplyClock()
    {
        var settings = _context!.Settings;

        Capture(settings, OriginalSecondsKey, AdvancedKey, "ShowSecondsInSystemClock");

        WriteDword(AdvancedKey, "ShowSecondsInSystemClock", settings.GetBool("clock-seconds") ? 1 : 0);

        var format = settings.GetString("clock-format").Trim();
        if (format.Length > 0)
        {
            Capture(settings, OriginalFormatKey, InternationalKey, "sShortTime", isString: true);
            WriteString(InternationalKey, "sShortTime", format);
        }
        else RestoreValue(settings, OriginalFormatKey, InternationalKey, "sShortTime", isString: true);
    }

    private void RestoreClock()
    {
        var settings = _context?.Settings;
        if (settings is null) return;

        RestoreValue(settings, OriginalSecondsKey, AdvancedKey, "ShowSecondsInSystemClock");
        RestoreValue(settings, OriginalFormatKey, InternationalKey, "sShortTime", isString: true);
    }

    private void ApplyVisibility()
    {
        var settings = _context!.Settings;

        var search = IndexOf(SearchOptions, settings.GetString("search-mode", SearchOptions[0]));
        WriteDword(SearchKey, "SearchboxTaskbarMode", search);
        WriteDword(AdvancedKey, "ShowTaskViewButton", settings.GetBool("taskview") ? 1 : 0);
        WriteDword(AdvancedKey, "TaskbarDa", settings.GetBool("widgets", true) ? 1 : 0);
        WriteDword(AdvancedKey, "ShowCopilotButton", settings.GetBool("copilot") ? 1 : 0);

        var combine = IndexOf(CombineOptions, settings.GetString("combine-mode", CombineOptions[0]));
        WriteDword(AdvancedKey, "TaskbarGlomLevel", combine);

        var align = IndexOf(AlignOptions, settings.GetString("align", AlignOptions[0]));
        WriteDword(AdvancedKey, "TaskbarAl", align == 0 ? 1 : 0);
        WriteDword(AdvancedKey, "TaskbarEndTask", settings.GetBool("end-task") ? 1 : 0);
    }

    private void ApplyAppearance()
    {
        var settings = _context!.Settings;

        var iconSize = IndexOf(IconSizeOptions, settings.GetString("icon-size", IconSizeOptions[1]));
        WriteDword(AdvancedKey, "TaskbarSi", iconSize);

        WriteDword(PersonalizeKey, "EnableTransparency", settings.GetBool("transparency", true) ? 1 : 0);
        WriteDword(PersonalizeKey, "ColorPrevalence", settings.GetBool("accent-taskbar") ? 1 : 0);
        WriteDword(ExplorerKey, "EnableAutoTray", settings.GetBool("show-all-tray") ? 0 : 1);
    }

    private void RestoreAppearance()
    {
        var settings = _context?.Settings;
        if (settings is null) return;

        RestoreValue(settings, OriginalIconSizeKey, AdvancedKey, "TaskbarSi");
        RestoreValue(settings, OriginalTransparencyKey, PersonalizeKey, "EnableTransparency");
        RestoreValue(settings, OriginalAccentTaskbarKey, PersonalizeKey, "ColorPrevalence");
        RestoreValue(settings, OriginalAutoTrayKey, ExplorerKey, "EnableAutoTray");
    }

    private void SyncFromRegistry()
    {
        var settings = _context!.Settings;

        if (settings.GetString("clock-seconds").Length == 0)
            settings.Set("clock-seconds", (ReadDword(AdvancedKey, "ShowSecondsInSystemClock") ?? 0) == 1);

        if (settings.GetString("search-mode").Length == 0)
        {
            var mode = ReadDword(SearchKey, "SearchboxTaskbarMode") ?? 0;
            settings.Set("search-mode", SearchOptions[Math.Clamp(mode, 0, 3)]);
        }

        if (settings.GetString("taskview").Length == 0)
            settings.Set("taskview", (ReadDword(AdvancedKey, "ShowTaskViewButton") ?? 0) == 1);

        if (settings.GetString("widgets").Length == 0)
            settings.Set("widgets", (ReadDword(AdvancedKey, "TaskbarDa") ?? 1) == 1);

        if (settings.GetString("copilot").Length == 0)
            settings.Set("copilot", (ReadDword(AdvancedKey, "ShowCopilotButton") ?? 0) == 1);

        if (settings.GetString("combine-mode").Length == 0)
        {
            var combine = ReadDword(AdvancedKey, "TaskbarGlomLevel") ?? 0;
            settings.Set("combine-mode", CombineOptions[Math.Clamp(combine, 0, 2)]);
        }

        if (settings.GetString("align").Length == 0)
            settings.Set("align", (ReadDword(AdvancedKey, "TaskbarAl") ?? 1) == 0 ? AlignOptions[1] : AlignOptions[0]);

        if (settings.GetString("end-task").Length == 0)
            settings.Set("end-task", (ReadDword(AdvancedKey, "TaskbarEndTask") ?? 0) == 1);

        if (settings.GetString("icon-size").Length == 0)
        {
            var size = ReadDword(AdvancedKey, "TaskbarSi") ?? 1;
            settings.Set("icon-size", IconSizeOptions[Math.Clamp(size, 0, 2)]);
        }

        if (settings.GetString("transparency").Length == 0)
            settings.Set("transparency", (ReadDword(PersonalizeKey, "EnableTransparency") ?? 1) == 1);

        if (settings.GetString("accent-taskbar").Length == 0)
            settings.Set("accent-taskbar", (ReadDword(PersonalizeKey, "ColorPrevalence") ?? 0) == 1);

        if (settings.GetString("show-all-tray").Length == 0)
            settings.Set("show-all-tray", (ReadDword(ExplorerKey, "EnableAutoTray") ?? 1) == 0);
    }

    private void CaptureOriginals()
    {
        var settings = _context!.Settings;
        Capture(settings, OriginalSearchKey, SearchKey, "SearchboxTaskbarMode");
        Capture(settings, OriginalTaskViewKey, AdvancedKey, "ShowTaskViewButton");
        Capture(settings, OriginalWidgetsKey, AdvancedKey, "TaskbarDa");
        Capture(settings, OriginalCopilotKey, AdvancedKey, "ShowCopilotButton");
        Capture(settings, OriginalCombineKey, AdvancedKey, "TaskbarGlomLevel");
        Capture(settings, OriginalAlignKey, AdvancedKey, "TaskbarAl");
        Capture(settings, OriginalEndTaskKey, AdvancedKey, "TaskbarEndTask");
        Capture(settings, OriginalIconSizeKey, AdvancedKey, "TaskbarSi");
        Capture(settings, OriginalTransparencyKey, PersonalizeKey, "EnableTransparency");
        Capture(settings, OriginalAccentTaskbarKey, PersonalizeKey, "ColorPrevalence");
        Capture(settings, OriginalAutoTrayKey, ExplorerKey, "EnableAutoTray");
    }

    private void RestoreVisibility()
    {
        var settings = _context?.Settings;
        if (settings is null) return;

        RestoreValue(settings, OriginalSearchKey, SearchKey, "SearchboxTaskbarMode");
        RestoreValue(settings, OriginalTaskViewKey, AdvancedKey, "ShowTaskViewButton");
        RestoreValue(settings, OriginalWidgetsKey, AdvancedKey, "TaskbarDa");
        RestoreValue(settings, OriginalCopilotKey, AdvancedKey, "ShowCopilotButton");
        RestoreValue(settings, OriginalCombineKey, AdvancedKey, "TaskbarGlomLevel");
        RestoreValue(settings, OriginalAlignKey, AdvancedKey, "TaskbarAl");
        RestoreValue(settings, OriginalEndTaskKey, AdvancedKey, "TaskbarEndTask");
    }

    private static void Capture(IModuleSettings settings, string originalKey, string registryKey, string name, bool isString = false)
    {
        if (ReadString(BackupKey, originalKey) is not null) return;
        var legacy = settings.GetString(originalKey);
        var original = legacy.Length > 0 ? legacy : (isString ? ReadString(registryKey, name) : ReadDword(registryKey, name)?.ToString()) ?? "-";
        WriteString(BackupKey, originalKey, original);
    }

    private void RestoreValue(IModuleSettings settings, string originalKey, string registryKey, string name, bool isString = false)
    {
        var legacy = settings.GetString(originalKey);
        var stored = ReadString(BackupKey, originalKey) ?? (legacy.Length > 0 ? legacy : null);
        if (stored is null) return;

        if (stored == "-")
        {
            DeleteValue(registryKey, name);
        }
        else if (isString)
        {
            WriteString(registryKey, name, stored);
        }
        else if (int.TryParse(stored, out var number))
        {
            WriteDword(registryKey, name, number);
        }

        if (settings.GetString(originalKey).Length > 0) settings.Set(originalKey, "");
        DeleteValue(BackupKey, originalKey);
    }

    private static int IndexOf(string[] options, string value)
    {
        var index = Array.FindIndex(options, option => string.Equals(option, value, StringComparison.CurrentCultureIgnoreCase));
        return index < 0 ? 0 : index;
    }

    private static int? ReadDword(string key, string name)
    {
        using var sub = Registry.CurrentUser.OpenSubKey(key);
        return sub?.GetValue(name) as int?;
    }

    private static string? ReadString(string key, string name)
    {
        using var sub = Registry.CurrentUser.OpenSubKey(key);
        return sub?.GetValue(name) as string;
    }

    private static void WriteDword(string key, string name, int value)
    {
        if (ReadDword(key, name) == value) return;
        using var sub = Registry.CurrentUser.CreateSubKey(key);
        sub.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void WriteString(string key, string name, string value)
    {
        if (ReadString(key, name) == value) return;
        using var sub = Registry.CurrentUser.CreateSubKey(key);
        sub?.SetValue(name, value, RegistryValueKind.String);
    }

    private static void DeleteValue(string key, string name)
    {
        using var sub = Registry.CurrentUser.OpenSubKey(key, writable: true);
        sub?.DeleteValue(name, throwOnMissingValue: false);
    }

    private static void BroadcastSettingChange() => _ = BroadcastSettingChangeAsync();

    private static Task BroadcastSettingChangeAsync() =>
        SettingsChangeBroadcaster.BroadcastAsync("TraySettings", "ImmersiveColorSet", "intl");
}
