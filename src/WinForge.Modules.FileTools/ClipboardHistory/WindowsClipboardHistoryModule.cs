using System.Diagnostics;
using System.Runtime.CompilerServices;
using WinForge.Core;

namespace WinForge.FileTools.ClipboardHistory;

public sealed class WindowsClipboardHistoryModule : ITweakModule
{
    private ClipboardHistoryShortcuts _shortcuts = null!;

    public string Id => "windows-clipboard-history";
    public string Name => "Windows Pano Geçmişi";
    public string Category => "Verimlilik";
    public string Description => "Win+V ile Windows'un pano geçmişini açar. WinForge arşivi etkinse Win+Alt+V ile açılır.";
    public string? Warning => null;
    public bool IsActive => _shortcuts.UseWindows;
    public bool IsPersistent => true;
    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new()
        {
            Key = "windows-clipboard-settings", Kind = SettingKind.Action, Label = "Windows pano ayarlarını aç",
            Execute = () => { using var settings = Process.Start(new ProcessStartInfo("ms-settings:clipboard") { UseShellExecute = true }); }
        }
    ];

    public void Initialize(IModuleContext context) => _shortcuts = ClipboardHistoryShortcuts.For(context);
    public void Activate() => _shortcuts.SetUseWindows(true);
    public void Deactivate() => _shortcuts.SetUseWindows(false);
    public void Apply() { }
}

internal sealed class ClipboardHistoryShortcuts
{
    private static readonly ConditionalWeakTable<object, ClipboardHistoryShortcuts> Hosts = new();

    internal static ClipboardHistoryShortcuts For(IModuleContext context) =>
        Hosts.GetOrCreateValue(context is IQuickActionContext provider ? provider.QuickActions : context);

    internal bool UseWindows { get; private set; }
    internal event Action<bool>? Changed;

    internal void SetUseWindows(bool value)
    {
        if (UseWindows == value) return;
        Changed?.Invoke(value);
        UseWindows = value;
    }
}
