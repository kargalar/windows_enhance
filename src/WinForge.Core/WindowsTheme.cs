using Microsoft.Win32;

namespace WinForge.Core;

public enum WindowsThemeTarget { AppsAndSystem, Apps, System }

public readonly record struct WindowsThemeSnapshot(int? Apps, int? System);

public readonly record struct WindowsThemePlan(TimeOnly LightStart, TimeOnly DarkStart, WindowsThemeTarget Target)
{
    public bool IsLightAt(TimeOnly now) => LightStart == DarkStart || (LightStart < DarkStart
        ? now >= LightStart && now < DarkStart
        : now >= LightStart || now < DarkStart);
}

internal static class WindowsTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsValue = "AppsUseLightTheme";
    private const string SystemValue = "SystemUsesLightTheme";

    internal static WindowsThemeSnapshot Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
        return new(key?.GetValue(AppsValue) as int?, key?.GetValue(SystemValue) as int?);
    }

    internal static bool Toggle(WindowsThemeTarget target)
    {
        var current = Read();
        var light = ((target == WindowsThemeTarget.System ? current.System : current.Apps) ?? 1) != 1;
        Apply(light, target);
        return light;
    }

    internal static void Apply(bool light, WindowsThemeTarget target)
    {
        using var key = Registry.CurrentUser.CreateSubKey(PersonalizeKey);
        var value = light ? 1 : 0;
        var changeApps = target != WindowsThemeTarget.System && (key.GetValue(AppsValue) as int? ?? 1) != value;
        var changeSystem = target != WindowsThemeTarget.Apps && (key.GetValue(SystemValue) as int? ?? 1) != value;
        if (changeApps) key.SetValue(AppsValue, value, RegistryValueKind.DWord);
        if (changeSystem) key.SetValue(SystemValue, value, RegistryValueKind.DWord);
        if (changeApps || changeSystem) SettingsChangeBroadcaster.Broadcast("ImmersiveColorSet");
    }

    internal static void Restore(WindowsThemeSnapshot original)
    {
        if (Read() == original) return;
        using var key = Registry.CurrentUser.CreateSubKey(PersonalizeKey);
        RestoreValue(key, AppsValue, original.Apps);
        RestoreValue(key, SystemValue, original.System);
        SettingsChangeBroadcaster.Broadcast("ImmersiveColorSet");
    }

    private static void RestoreValue(RegistryKey key, string name, int? value)
    {
        if (value is { } number) key.SetValue(name, number, RegistryValueKind.DWord);
        else key.DeleteValue(name, throwOnMissingValue: false);
    }
}
