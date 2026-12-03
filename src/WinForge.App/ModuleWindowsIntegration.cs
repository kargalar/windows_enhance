namespace WinForge.App;

internal static class ModuleWindowsIntegration
{
    // Native modules configure Windows-owned features. Half modules combine a
    // Windows-owned feature, shell component, or event-driven runtime with WinForge logic.
    internal static string? For(string moduleId) => moduleId switch
    {
        "classic-context-menu" or "default-apps" or "default-paths" or "explorer-tweaks"
            or "mouse-settings" or "numlock-startup" or "startup" or "window-tweaks" or "windows-security-notifications"
            or "windows-shell-shortcuts" or "windows-clipboard-history" or "windows-taskbar-settings" or "windows-start-settings"
            or "windows-context-menu-commands" or "windows-snap-settings" => "native",

        "always-on-top" or "auto-tiling" or "crop-and-lock" or "fancy-zones" or "window-control"
            or "display-brightness" or "mouse" or "theme-switch"
            or "context-menu" or "explorer-command-bar" or "explorer-folder-sizes" or "explorer-mouse-navigation"
            or "explorer-navigation" or "file-locksmith" or "modern-folder-dialog"
            or "media-flyout" or "net-speed" or "notifications-placement" or "start-menu" or "taskbar"
            or "automation" or "combination-translator" or "desktop-shortcuts" or "keyboard-manager"
            or "media-shortcuts" or "monitor-shortcuts" or "program-shortcuts" or "system-shortcuts" or "window-shortcuts"
            or "clipboard-history" or "clipboardline" => "half",

        _ => null
    };
}
