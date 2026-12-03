using System.Diagnostics;
using System.Text.Json;
using WinForge.Core;

namespace WinForge.Modules.Extras;

public sealed class StartMenuModule : CombinedModule, IModulePanel
{
    private readonly StartAppearanceModule _appearance;
    public StartMenuModule() : this(new StartAppearanceModule()) { }
    private StartMenuModule(StartAppearanceModule appearance) : base(
        new Part("cursor-monitor-enabled", "Konum", new StartMenuPlacementModule(), false, "Başlat ve arama fareyi monitörler arasında takip etsin"),
        new("cursor-taskbar-enabled", "Konum", new CursorTaskbarModule(), false, "Görev çubuğunu farenin bulunduğu monitörde göster"),
        new("appearance-enabled", "Tasarım", appearance)) => _appearance = appearance;

    public override string Id => "start-menu";
    public override string Name => "Başlat Menüsü";
    public override string Category => "Başlat";
    public override string Description => "Başlat menüsünün görünümünü, önerilerini ve Windows arama seçeneklerini tek yerden yönetin.";
    public object GetPanelState() => _appearance.GetPanelState();
    public void HandlePanelCommand(string action, JsonElement payload) => _appearance.HandlePanelCommand(action, payload);
    public event Action? PanelStateChanged
    {
        add => _appearance.PanelStateChanged += value;
        remove => _appearance.PanelStateChanged -= value;
    }
}

public sealed class WindowsStartSettingsModule : CombinedModule
{
    public WindowsStartSettingsModule() : base(
        [
            SettingsLink("open-windows-start-settings", "Windows Başlat ayarlarını aç", "ms-settings:personalization-start"),
            SettingsLink("open-windows-search-settings", "Windows arama ayarlarını aç", "ms-settings:search-permissions")
        ],
        new("cleanup-enabled", "Başlat temizliği", new StartTweaksModule()),
        new("search-enabled", "Arama temizliği", new SearchTweaksModule())) { }

    public override string Id => "windows-start-settings";
    public override string Name => "Windows Başlat ve Arama Ayarları";
    public override string Category => "Başlat";
    public override string Description => "Başlat önerilerini, son kullanılanları ve Windows arama tercihlerini yönetir.";
    public override bool IsPersistent => true;

    private static SettingDescriptor SettingsLink(string key, string label, string uri) => new()
    {
        Key = key, Label = label, Section = "Windows Ayarları", Kind = SettingKind.Action,
        Execute = () => { using var settings = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
    };
}
