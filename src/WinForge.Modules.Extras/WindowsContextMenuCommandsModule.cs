using Microsoft.Win32;
using WinForge.Core;

namespace WinForge.Modules.Extras;

public sealed class WindowsContextMenuCommandsModule : ITweakModule
{
    private const string Prefix = "WinForge.";
    private readonly string _root;
    private IModuleSettings _settings = null!;
    private static readonly (string Setting, string Path)[] Locations =
    [
        ("desktop-items", @"Directory\Background\shell"),
        ("folder-items", @"Directory\shell"),
        ("file-items", @"*\shell")
    ];

    public WindowsContextMenuCommandsModule() : this(@"Software\Classes") { }
    internal WindowsContextMenuCommandsModule(string root) => _root = root;

    public string Id => "windows-context-menu-commands";
    public string Name => "Windows Sağ Tık Komutları";
    public string Category => "Gezgin";
    public string Description => "Dosya Gezgini'nin WinForge kapalıyken de çalıştırdığı sağ tık komutlarını kaydeder.";
    public string? Warning => "Windows 11’de komutlar Daha fazla seçenek göster menüsünde görünür.";
    public bool IsActive { get; private set; }
    public bool IsPersistent => true;

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new() { Key = "desktop-items", Label = "Masaüstü ve klasör arka planı", Kind = SettingKind.Text, Default = "",
            Description = "Başlık|Komut; Başlık2|Komut2 biçiminde yazın. Örnek: Not Defteri|notepad.exe" },
        new() { Key = "folder-items", Label = "Klasörler", Kind = SettingKind.Text, Default = "",
            Description = "Klasörlere sağ tıklanınca görünür. Dosya yolu için %1 kullanılabilir." },
        new() { Key = "file-items", Label = "Dosyalar", Kind = SettingKind.Text, Default = "",
            Description = "Dosyalara sağ tıklanınca görünür. Seçili dosya için %1 kullanılabilir." }
    ];

    public void Initialize(IModuleContext context) => _settings = context.Settings;

    public void Activate()
    {
        if (IsActive) return;
        IsActive = true;
        Apply();
    }

    public void Deactivate()
    {
        foreach (var (_, path) in Locations) Sync(path, []);
        Reg.Broadcast("ShellState");
        IsActive = false;
    }

    public void Apply()
    {
        if (!IsActive) return;
        foreach (var (setting, path) in Locations) Sync(path, Parse(_settings.GetString(setting)));
        Reg.Broadcast("ShellState");
    }

    private void Sync(string path, List<(string Label, string Command)> entries)
    {
        var root = $@"{_root}\{path}";
        if (entries.Count > 0)
        {
            using var shell = Registry.CurrentUser.CreateSubKey(root);
            for (var index = 0; index < entries.Count; index++)
            {
                var (label, command) = entries[index];
                using var item = shell.CreateSubKey(Prefix + index);
                if (!Equals(item.GetValue(null), label)) item.SetValue(null, label, RegistryValueKind.String);
                using var commandKey = item.CreateSubKey("command");
                if (!Equals(commandKey.GetValue(null), command)) commandKey.SetValue(null, command, RegistryValueKind.String);
            }
        }

        using var existing = Registry.CurrentUser.OpenSubKey(root, writable: true);
        if (existing is null) return;
        var wanted = Enumerable.Range(0, entries.Count).Select(index => Prefix + index).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in existing.GetSubKeyNames())
        {
            if (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && name.Length > Prefix.Length &&
                name.AsSpan(Prefix.Length).IndexOfAnyExceptInRange('0', '9') < 0 && !wanted.Contains(name))
                existing.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
        }
    }

    private static List<(string Label, string Command)> Parse(string text)
    {
        var entries = new List<(string Label, string Command)>();
        foreach (var raw in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = raw.IndexOf('|');
            if (separator <= 0) continue;
            var label = raw[..separator].Trim();
            var command = raw[(separator + 1)..].Trim();
            if (label.Length > 0 && command.Length > 0) entries.Add((label, command));
        }
        return entries;
    }
}
