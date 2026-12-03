using System.Runtime.InteropServices;

namespace WinForge.Modules.Extras;

internal static class DisplayDevices
{
    private const uint AttachedToDesktopOrActive = 1;
    private const uint MirroringDriver = 8;
    private const uint GetDeviceInterfaceName = 1;

    internal static bool IsActive(uint flags) =>
        (flags & (AttachedToDesktopOrActive | MirroringDriver)) == AttachedToDesktopOrActive;

    internal static IEnumerable<Device> Enumerate(string? displayName = null)
    {
        var flags = displayName is null ? 0u : GetDeviceInterfaceName;
        for (uint index = 0; ; index++)
        {
            var device = new Device { Size = Marshal.SizeOf<Device>() };
            if (!EnumDisplayDevices(displayName, index, ref device, flags)) yield break;
            yield return device;
        }
    }

    internal static string? GetMonitorInstanceId(string interfacePath)
    {
        const string prefix = @"\\?\";
        if (!interfacePath.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parts = interfacePath[prefix.Length..].Split('#');
        return parts.Length == 4 ? string.Join('\\', parts.Take(3)) : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Device
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? name, uint index, ref Device device, uint flags);
}
