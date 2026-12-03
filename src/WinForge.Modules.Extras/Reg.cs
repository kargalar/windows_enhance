using Microsoft.Win32;
using System.Text.Json;
using WinForge.Core;

namespace WinForge.Modules.Extras;

internal static class Reg
{
    public static object? ReadValue(string key, string name)
    {
        using var sub = Registry.CurrentUser.OpenSubKey(key);
        return sub?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    public static int? ReadDword(string key, string name) => ReadValue(key, name) as int?;

    public static bool KeyExists(string key)
    {
        using var sub = Registry.CurrentUser.OpenSubKey(key);
        return sub is not null;
    }

    public static void WriteDword(string key, string name, int value)
    {
        using var sub = Registry.CurrentUser.CreateSubKey(key);
        sub?.SetValue(name, value, RegistryValueKind.DWord);
    }

    public static void WriteString(string key, string name, string value)
    {
        using var sub = Registry.CurrentUser.CreateSubKey(key);
        sub?.SetValue(name, value, RegistryValueKind.String);
    }

    public static void DeleteValue(string key, string name)
    {
        using var sub = Registry.CurrentUser.OpenSubKey(key, writable: true);
        sub?.DeleteValue(name, throwOnMissingValue: false);
    }

    public static void DeleteTree(string key) => Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);

    public static void Broadcast(params string[] areas) => SettingsChangeBroadcaster.Broadcast(areas);
}

internal sealed class RegSnapshot
{
    private readonly string _key;
    private readonly string _name;
    private readonly object? _value;
    private readonly string? _backupKey;

    public RegSnapshot(string key, string name, string? backupKey = null)
    {
        _key = key;
        _name = name;
        _backupKey = backupKey;
        if (backupKey is not null && Reg.ReadValue(backupKey, name) is string backup)
        {
            var original = JsonSerializer.Deserialize<RegistryValue>(backup)
                ?? throw new InvalidOperationException("Windows ayar yedeği okunamadı.");
            _value = original.Number is { } number ? number : original.Text;
        }
        else
        {
            _value = Reg.ReadValue(key, name);
            if (backupKey is not null)
                Reg.WriteString(backupKey, name, JsonSerializer.Serialize(new RegistryValue(_value as int?, _value as string)));
        }
    }

    public void Restore()
    {
        switch (_value)
        {
            case int number:
                Reg.WriteDword(_key, _name, number);
                break;
            case string text:
                Reg.WriteString(_key, _name, text);
                break;
            default:
                Reg.DeleteValue(_key, _name);
                break;
        }
        if (_backupKey is not null) Reg.DeleteValue(_backupKey, _name);
    }

    private sealed record RegistryValue(int? Number, string? Text);
}
