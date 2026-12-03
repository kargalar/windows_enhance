using System.Runtime.InteropServices;
using WinForge.Core;

namespace WinForge.Modules.Extras;

internal sealed record InternalPanelBrightness(string Id, string Name, byte Current, IReadOnlyList<byte> Levels);

/// <summary>Reads and adjusts built-in display panels through the Windows WMI monitor provider.</summary>
internal static class InternalPanelBrightnessService
{
    private const string NamespacePath = @"root\wmi";
    private const string BrightnessClass = "WmiMonitorBrightness";
    private const string BrightnessMethodsClass = "WmiMonitorBrightnessMethods";
    private const string InternalIdPrefix = "internal:";

    internal static IReadOnlyList<InternalPanelBrightness> Discover(IReadOnlySet<string> activeMonitorInstanceIds)
    {
        if (activeMonitorInstanceIds.Count == 0) return Array.Empty<InternalPanelBrightness>();
        try
        {
            using var management = new WindowsManagement(NamespacePath);
            var results = management.Query($"SELECT InstanceName, CurrentBrightness, Level FROM {BrightnessClass} WHERE Active = TRUE",
                "InstanceName", "CurrentBrightness", "Level");
            var panels = new List<InternalPanelBrightness>();
            foreach (var item in results)
            {
                var instanceName = item["InstanceName"] as string;
                if (instanceName is null || !IsActiveMonitorInstance(instanceName, activeMonitorInstanceIds) ||
                    item["CurrentBrightness"] is null) continue;
                var current = Convert.ToByte(item["CurrentBrightness"], System.Globalization.CultureInfo.InvariantCulture);
                var levels = item["Level"] is Array values
                    ? values.Cast<object>().Select(value => Convert.ToByte(value, System.Globalization.CultureInfo.InvariantCulture))
                        .Distinct().Order().ToArray()
                    : Array.Empty<byte>();
                if (levels.Length == 0) continue;
                panels.Add(new InternalPanelBrightness(InternalIdPrefix + instanceName,
                    $"Dahili ekran · {FormatDisplayName(instanceName)}", current, levels));
            }
            return panels;
        }
        catch (COMException) { return Array.Empty<InternalPanelBrightness>(); }
        catch (UnauthorizedAccessException) { return Array.Empty<InternalPanelBrightness>(); }
        catch (PlatformNotSupportedException) { return Array.Empty<InternalPanelBrightness>(); }
    }

    internal static bool IsActiveMonitorInstance(string instanceName, IReadOnlySet<string> activeMonitorInstanceIds)
    {
        if (activeMonitorInstanceIds.Contains(instanceName)) return true;
        return activeMonitorInstanceIds.Contains(GetPnpInstanceName(instanceName));
    }

    internal static bool MatchesMonitorInstance(string instanceName, string monitorId) =>
        string.Equals(instanceName, monitorId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(GetPnpInstanceName(instanceName), monitorId, StringComparison.OrdinalIgnoreCase);

    private static string GetPnpInstanceName(string instanceName)
    {
        // The WMI monitor provider appends a numeric instance suffix to the PnP monitor ID.
        var suffixStart = instanceName.LastIndexOf('_');
        return suffixStart >= 0 && uint.TryParse(instanceName.AsSpan(suffixStart + 1), out _)
            ? instanceName[..suffixStart] : instanceName;
    }

    internal static bool IsInternalId(string id) => id.StartsWith(InternalIdPrefix, StringComparison.OrdinalIgnoreCase);
    internal static string GetInstanceName(string id) => id[InternalIdPrefix.Length..];

    internal static byte MapPercentToLevel(int percent, IReadOnlyList<byte> levels)
    {
        if (levels.Count == 0) return 0;
        var minimum = levels.Min();
        var maximum = levels.Max();
        var requested = minimum + (maximum - minimum) * Math.Clamp(percent, 0, 100) / 100d;
        return levels.MinBy(level => Math.Abs(level - requested));
    }

    internal static int MapLevelToPercent(byte level, IReadOnlyList<byte> levels)
    {
        if (levels.Count == 0) return 0;
        var minimum = levels.Min();
        var maximum = levels.Max();
        if (maximum == minimum) return 0;
        return (int)Math.Round((Math.Clamp(level, minimum, maximum) - minimum) * 100d / (maximum - minimum));
    }

    internal sealed class Writer : IDisposable
    {
        private WindowsManagement? _management;
        private Dictionary<string, string>? _paths;

        internal bool SetBrightness(InternalPanelBrightness panel, byte brightness)
        {
            try
            {
                _management ??= new WindowsManagement(NamespacePath);
                _paths ??= ReadPaths(_management);
                if (!_paths.TryGetValue(GetInstanceName(panel.Id), out var path)) return false;
                return _management.Invoke(path, BrightnessMethodsClass, "WmiSetBrightness",
                    // Ask Windows to apply the level without a transition delay.
                    new Dictionary<string, object> { ["Timeout"] = 0u, ["Brightness"] = brightness }) == 0;
            }
            catch (COMException) { Dispose(); }
            catch (UnauthorizedAccessException) { Dispose(); }
            catch (PlatformNotSupportedException) { Dispose(); }
            return false;
        }

        private static Dictionary<string, string> ReadPaths(WindowsManagement management)
        {
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in management.Query($"SELECT InstanceName, __PATH FROM {BrightnessMethodsClass} WHERE Active = TRUE",
                         "InstanceName", "__PATH"))
                if (row["InstanceName"] is string name && row["__PATH"] is string path) paths[name] = path;
            return paths;
        }

        public void Dispose()
        {
            _management?.Dispose();
            _management = null;
            _paths = null;
        }
    }

    private static string FormatDisplayName(string instanceName) =>
        instanceName.Split('\\', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Windows paneli";
}
