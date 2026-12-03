using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinForge.Core;

namespace WinForge.Modules.Extras;

internal sealed class ProgramShellLinks(string? folder = null)
{
    private const uint Create = 0x00000002;
    private const uint Delete = 0x00000004;
    private const uint UpdateItem = 0x00002000;
    private const uint PathNotification = 0x1005; // SHCNF_PATHW | SHCNF_FLUSH
    private static readonly Regex OwnedName = new(@" \(WinForge [0-9A-F]{64}\)\.lnk$", RegexOptions.CultureInvariant);
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");

    internal sealed record Entry(string Id, string Name, string Target, string Arguments, ushort Hotkey);

    internal static Entry CreateEntry(ShortcutActionRule rule)
    {
        var shortcut = ActionShortcut.Parse(rule.Shortcut);
        var controlAlt = HotkeyModifiers.Control | HotkeyModifiers.Alt;
        if (shortcut.Mouse.Length != 0 ||
            (shortcut.Modifiers != controlAlt && shortcut.Modifiers != (controlAlt | HotkeyModifiers.Shift)) ||
            shortcut.Key is not (>= 'A' and <= 'Z' or >= '0' and <= '9' or >= 0x70 and <= 0x87))
            throw new FormatException(Localization.IsTurkish()
                ? "Windows kısayolu için Ctrl+Alt veya Ctrl+Alt+Shift ile bir harf, rakam ya da işlev tuşu kullanın."
                : "For a Windows shortcut, use Ctrl+Alt or Ctrl+Alt+Shift with a letter, digit, or function key.");

        // Shell link modifiers use HOTKEYF_SHIFT=1, HOTKEYF_CONTROL=2, HOTKEYF_ALT=4.
        var flags = (shortcut.Modifiers & HotkeyModifiers.Shift) != 0 ? 7 : 6;
        var hotkey = (ushort)((flags << 8) | shortcut.Key);
        if (rule.Action == "downloads")
            return new(rule.Id, rule.Name, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "shell:Downloads", hotkey);
        if (rule.Action is "task-manager" or "command-prompt")
            return new(rule.Id, rule.Name, Path.Combine(Environment.SystemDirectory, rule.Action == "task-manager" ? "Taskmgr.exe" : "cmd.exe"), "", hotkey);
        if (rule.Action is "shutdown" or "restart")
            return new(rule.Id, rule.Name, Path.Combine(Environment.SystemDirectory, "shutdown.exe"), rule.Action == "shutdown" ? "/s /t 0" : "/r /t 0", hotkey);

        var target = Environment.ExpandEnvironmentVariables(rule.Value.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(target))
            throw new FormatException(Localization.IsTurkish() ? "Windows kısayolu için hedefin tam yolunu girin." : "Enter the full target path for a Windows shortcut.");
        target = Path.GetFullPath(target);
        return new(rule.Id, rule.Name, target, rule.Action == "explorer" || Directory.Exists(target) ? "" : rule.Arguments, hotkey);
    }

    internal void Sync(IEnumerable<ShortcutActionRule> rules)
    {
        var desired = rules.Select(CreateEntry).ToDictionary(FileName, StringComparer.OrdinalIgnoreCase);
        var programs = folder ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (string.IsNullOrEmpty(programs))
        {
            if (desired.Count == 0) return;
            throw new DirectoryNotFoundException("Windows Start Menu Programs folder is unavailable.");
        }
        var directory = folder ?? Path.Combine(programs, "WinForge Shortcuts");
        if (!Directory.Exists(directory) && desired.Count == 0) return;
        Directory.CreateDirectory(directory);

        var oldLinks = Directory.EnumerateFiles(directory, "*.lnk")
            .Where(path => OwnedName.IsMatch(Path.GetFileName(path)) && !desired.ContainsKey(Path.GetFileName(path)))
            .ToArray();
        var additions = new List<(string Destination, Entry Entry)>();
        foreach (var (name, entry) in desired)
        {
            var destination = Path.Combine(directory, name);
            if (File.Exists(destination)) continue;
            if (!File.Exists(entry.Target) && !Directory.Exists(entry.Target))
                throw new FileNotFoundException(Localization.IsTurkish() ? "Windows kısayolunun hedefi bulunamadı." : "The Windows shortcut target was not found.", entry.Target);
            CheckAvailable(entry.Hotkey, oldLinks);
            additions.Add((destination, entry));
        }

        foreach (var existing in oldLinks)
        {
            File.Delete(existing);
            SHChangeNotify(Delete, PathNotification, existing, IntPtr.Zero);
        }
        foreach (var (destination, entry) in additions)
        {
            SaveLink(destination, entry);
            SHChangeNotify(Create, PathNotification, destination, IntPtr.Zero);
            SHChangeNotify(UpdateItem, PathNotification, destination, IntPtr.Zero);
        }
    }

    private static void CheckAvailable(ushort hotkey, string[] oldLinks)
    {
        const int probeId = 0x6F2A;
        const int alreadyRegistered = 1409;
        var modifiers = (hotkey >> 8) == 7 ? 7u : 3u;
        if (Native.RegisterHotKey(IntPtr.Zero, probeId, modifiers, (uint)(hotkey & 0xFF)))
        {
            Native.UnregisterHotKey(IntPtr.Zero, probeId);
            return;
        }
        var error = Marshal.GetLastWin32Error();
        if (error != alreadyRegistered) throw new System.ComponentModel.Win32Exception(error);
        if (!oldLinks.Any(path => ReadHotkey(path) == hotkey))
            throw new InvalidOperationException(Localization.IsTurkish()
                ? "Bu Windows kısayolu zaten kullanılıyor. Başka bir tuş kombinasyonu seçin."
                : "This Windows shortcut is already in use. Choose another key combination.");
    }

    private static string FileName(Entry entry)
    {
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entry)));
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(entry.Name.Take(48).Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();
        return $"{name} (WinForge {digest}).lnk";
    }

    private static void SaveLink(string path, Entry entry)
    {
        var link = CreateLink();
        try
        {
            link.SetPath(entry.Target);
            link.SetDescription(entry.Name);
            if (entry.Arguments.Length > 0) link.SetArguments(entry.Arguments);
            link.SetHotkey(entry.Hotkey);
            ((IPersistFile)link).Save(path, true);
        }
        finally { Marshal.ReleaseComObject(link); }
    }

    internal static ushort ReadHotkey(string path)
    {
        var link = CreateLink();
        try
        {
            ((IPersistFile)link).Load(path, 0);
            link.GetHotkey(out var hotkey);
            return hotkey;
        }
        finally { Marshal.ReleaseComObject(link); }
    }

    private static IShellLink CreateLink() => (IShellLink)Activator.CreateInstance(Type.GetTypeFromCLSID(ShellLinkClass)!)!;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint eventId, uint flags, string path, IntPtr unused);

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, IntPtr findData, uint flags);
        void GetIdList(out IntPtr list);
        void SetIdList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int count);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int count);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort hotkey);
        void SetHotkey(ushort hotkey);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
