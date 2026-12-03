using System.Runtime.InteropServices;
using System.Text;
using WinForge.Core;

namespace WinForge.Modules.Extras;

internal sealed class DisplayBrightnessSession : IDisposable
{
    private readonly long _discoveredAt = Environment.TickCount64;
    private readonly Dictionary<string, int> _shortcutTargets = new(StringComparer.OrdinalIgnoreCase);
    private InternalPanelBrightnessService.Writer? _panelWriter;
    private string? Topology { get; init; }
    internal int ConnectedDisplayCount { get; }

    internal bool ShouldRetryDiscovery(bool writeFailed) =>
        Environment.TickCount64 - _discoveredAt >= 5000 &&
        (writeFailed || ConnectedDisplayCount == 0 || _monitors.Count + _internalPanels.Count < ConnectedDisplayCount);

    private static List<(DesktopDisplay Display, string?[] MonitorIds)> ReadActiveDisplays()
    {
        var attachedDevices = DisplayDevices.Enumerate().Where(device => DisplayDevices.IsActive(device.Flags))
            .Select(device => device.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var displays = new List<(DesktopDisplay, string?[])>();
        foreach (var display in DesktopDisplays.Enumerate().Where(display => attachedDevices.Contains(display.DeviceName)))
        {
            var monitors = DisplayDevices.Enumerate(display.DeviceName)
                .Where(device => DisplayDevices.IsActive(device.Flags))
                .Select(device => DisplayDevices.GetMonitorInstanceId(device.Id)).ToArray();
            if (monitors.Length > 0) displays.Add((display, monitors));
        }

        return displays;
    }

    private readonly List<PhysicalMonitor> _monitors;
    private readonly List<InternalPanelBrightness> _internalPanels;
    private bool _disposed;

    private DisplayBrightnessSession(List<PhysicalMonitor> monitors, IReadOnlyList<InternalPanelBrightness> internalPanels,
        int connectedDisplayCount)
    {
        _monitors = monitors;
        _internalPanels = internalPanels.ToList();
        ConnectedDisplayCount = connectedDisplayCount;
    }

    public IReadOnlyList<DisplayBrightnessMonitor> Monitors => _monitors
        .Select(monitor => monitor.Info is null ? null : monitor.Info with
        {
            Current = monitor.Current,
            Contrast = monitor.Contrast?.Snapshot(),
            Volume = monitor.Volume?.Snapshot(),
            InputSource = monitor.InputSource?.Snapshot(),
            ColorPreset = monitor.ColorPreset?.Snapshot(),
            VcpBrightness = monitor.GenericBrightness?.Snapshot()
        })
        .Where(monitor => monitor is not null)
        .Cast<DisplayBrightnessMonitor>()
        .Concat(_internalPanels.Select(panel => new DisplayBrightnessMonitor(panel.Id, panel.Name,
            panel.Levels.Count == 0 ? 0u : panel.Levels.Min(),
            panel.Levels.Count == 0 ? 0u : panel.Levels.Max(), panel.Current, true, IsInternalPanel: true)))
        .ToArray();

    public static DisplayBrightnessSession Discover() => Discover(brightnessOnly: false);

    internal static DisplayBrightnessSession DiscoverBrightnessOnly() => Discover(brightnessOnly: true);

    private static DisplayBrightnessSession Discover(bool brightnessOnly)
    {
        var active = ReadActiveDisplays();
        var activeMonitorIds = active.SelectMany(item => item.MonitorIds).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var panels = InternalPanelBrightnessService.Discover(activeMonitorIds);
        var monitors = new List<PhysicalMonitor>();
        foreach (var (display, monitorIds) in active)
        {
            // WMI already owns brightness when this display maps to a single known internal panel.
            if (brightnessOnly && monitorIds is [{ } monitorId] &&
                panels.Any(panel => InternalPanelBrightnessService.MatchesMonitorInstance(
                    InternalPanelBrightnessService.GetInstanceName(panel.Id), monitorId)))
                continue;

            var displayName = display.DeviceName;
            var handle = display.Handle;
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(handle, out var count) || count == 0) continue;

            var physical = new PhysicalMonitorInfo[count];
            if (!GetPhysicalMonitorsFromHMONITOR(handle, count, physical)) continue;

            for (var index = 0; index < physical.Length; index++)
            {
                var native = physical[index];
                if (native.Handle == IntPtr.Zero) continue;
                try
                {
                    var description = string.IsNullOrWhiteSpace(native.Description)
                        ? $"Fiziksel ekran {index + 1}"
                        : native.Description.Trim();
                    var brightnessSupported = TryReadBrightness(native.Handle, out var minimum, out var current,
                        out var maximum, attempts: brightnessOnly ? 1 : 3);
                    var supportedCodes = brightnessOnly ? null : GetCapabilities(native.Handle);
                    var genericBrightness = !brightnessOnly || !brightnessSupported
                        ? ReadFeature(native.Handle, 0x10, supportedCodes, attempts: brightnessOnly ? 1 : 3) : null;
                    var contrast = brightnessOnly ? null : ReadFeature(native.Handle, 0x12, supportedCodes);
                    var volume = brightnessOnly ? null : ReadFeature(native.Handle, 0x62, supportedCodes);
                    var inputSource = brightnessOnly ? null : ReadFeature(native.Handle, 0x60, supportedCodes);
                    var colorPreset = brightnessOnly ? null : ReadFeature(native.Handle, 0x14, supportedCodes);
                    if (!brightnessSupported && genericBrightness is null && contrast is null && volume is null && inputSource is null && colorPreset is null)
                    {
                        DestroyPhysicalMonitor(native.Handle);
                        continue;
                    }

                    var monitor = new DisplayBrightnessMonitor($"{displayName}:{index}", $"{displayName} · {description}",
                        minimum, maximum, current, brightnessSupported, contrast?.Snapshot(), volume?.Snapshot(),
                        inputSource?.Snapshot(), colorPreset?.Snapshot(), genericBrightness?.Snapshot());
                    monitors.Add(new PhysicalMonitor(monitor, native.Handle, minimum, maximum, current,
                        genericBrightness, contrast, volume, inputSource, colorPreset));
                }
                catch
                {
                    DestroyPhysicalMonitor(native.Handle);
                }
            }
        }

        return new DisplayBrightnessSession(monitors, panels, active.Count)
        {
            Topology = brightnessOnly ? GetTopology(active) : null
        };
    }

    internal bool HasCurrentTopology() => Topology is null ||
        string.Equals(Topology, GetTopology(ReadActiveDisplays()), StringComparison.OrdinalIgnoreCase);

    private static string GetTopology(IEnumerable<(DesktopDisplay Display, string?[] MonitorIds)> active) =>
        string.Join(';', active.Select(item => $"{item.Display.DeviceName}:{item.Display.Handle}:{string.Join(',', item.MonitorIds)}")
            .Order(StringComparer.Ordinal));

    public bool SetBrightness(string id, int percent, out int appliedPercent)
    {
        var success = SetBrightness(id, percent, skipUnchanged: false, out appliedPercent);
        if (success) _shortcutTargets.Remove(id);
        return success;
    }

    private bool SetBrightness(string id, int percent, bool skipUnchanged, out int appliedPercent)
    {
        ThrowIfDisposed();
        if (InternalPanelBrightnessService.IsInternalId(id))
        {
            var index = _internalPanels.FindIndex(candidate =>
                string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                appliedPercent = 0;
                return false;
            }
            var panel = _internalPanels[index];
            var brightness = InternalPanelBrightnessService.MapPercentToLevel(percent, panel.Levels);
            appliedPercent = InternalPanelBrightnessService.MapLevelToPercent(panel.Current, panel.Levels);
            if (skipUnchanged && panel.Current == brightness) return true;
            _panelWriter ??= new InternalPanelBrightnessService.Writer();
            if (!_panelWriter.SetBrightness(panel, brightness)) return false;
            appliedPercent = InternalPanelBrightnessService.MapLevelToPercent(brightness, panel.Levels);
            _internalPanels[index] = panel with { Current = brightness };
            return true;
        }
        var monitor = FindPhysicalMonitor(id);
        if (monitor is null)
        {
            appliedPercent = 0;
            return false;
        }

        if (monitor.Info?.SupportsBrightness != true)
        {
            if (monitor.GenericBrightness is null)
            {
                appliedPercent = 0;
                return false;
            }
            var genericValue = (uint)Math.Round(Math.Clamp(percent, 0, 100) * monitor.GenericBrightness.Maximum / 100d);
            if (skipUnchanged && genericValue == monitor.GenericBrightness.CurrentValue)
            {
                appliedPercent = monitor.GenericBrightness.Percent;
                return true;
            }
            if (!SetVCPFeature(monitor.Handle, 0x10, genericValue))
            {
                Thread.Sleep(40);
                if (!SetVCPFeature(monitor.Handle, 0x10, genericValue))
                {
                    appliedPercent = monitor.GenericBrightness.Percent;
                    return false;
                }
            }
            monitor.GenericBrightness.CurrentValue = genericValue;
            appliedPercent = monitor.GenericBrightness.Percent;
            return true;
        }

        var value = BrightnessPercent.ToMonitorValue(percent, monitor.Minimum, monitor.Maximum);
        if (skipUnchanged && value == monitor.Current)
        {
            appliedPercent = BrightnessPercent.FromMonitorValue(value, monitor.Minimum, monitor.Maximum);
            return true;
        }
        if (!SetMonitorBrightness(monitor.Handle, value))
        {
            Thread.Sleep(40);
            if (!SetMonitorBrightness(monitor.Handle, value))
            {
                var vcpValue = (uint)Math.Round(Math.Clamp(percent, 0, 100) * (monitor.Maximum > 0 ? monitor.Maximum : 100u) / 100d);
                if (SetVCPFeature(monitor.Handle, 0x10, vcpValue))
                {
                    if (monitor.GenericBrightness is not null) monitor.GenericBrightness.CurrentValue = vcpValue;
                    monitor.Current = value;
                    appliedPercent = BrightnessPercent.FromMonitorValue(value, monitor.Minimum, monitor.Maximum);
                    return true;
                }

                appliedPercent = BrightnessPercent.FromMonitorValue(monitor.Current, monitor.Minimum, monitor.Maximum);
                return false;
            }
        }

        monitor.Current = value;
        appliedPercent = BrightnessPercent.FromMonitorValue(value, monitor.Minimum, monitor.Maximum);
        return true;
    }

    internal (int Supported, int Applied, int Failed, int? Brightness) ApplyShortcutBrightness(BrightnessSteps steps)
    {
        ThrowIfDisposed();
        return ApplyMappedBrightness(Monitors, monitor =>
            steps.Apply(_shortcutTargets.GetValueOrDefault(monitor.Id, monitor.Percent)), (id, target) =>
            {
                if (!SetBrightness(id, target, skipUnchanged: true, out var applied)) return null;
                // A hardware level may be coarser than the configured step.
                _shortcutTargets[id] = target;
                return applied;
            });
    }

    internal void RefreshShortcutBrightness()
    {
        ThrowIfDisposed();
        foreach (var monitor in _monitors)
        {
            var id = monitor.Info!.Id;
            if (monitor.Info.SupportsBrightness)
            {
                if (GetMonitorBrightness(monitor.Handle, out _, out var current, out _) && monitor.Current != current)
                {
                    monitor.Current = current;
                    _shortcutTargets.Remove(id);
                }
            }
            else if (monitor.GenericBrightness is { } feature &&
                GetVCPFeatureAndVCPFeatureReply(monitor.Handle, 0x10, out _, out var current, out _) &&
                feature.CurrentValue != current)
            {
                feature.CurrentValue = current;
                _shortcutTargets.Remove(id);
            }
        }

        if (_internalPanels.Count == 0) return;
        var refreshedPanels = InternalPanelBrightnessService.Discover(_internalPanels
            .Select(panel => InternalPanelBrightnessService.GetInstanceName(panel.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase));
        for (var index = 0; index < _internalPanels.Count; index++)
        {
            var panel = _internalPanels[index];
            var refreshed = refreshedPanels.FirstOrDefault(candidate => candidate.Id.Equals(panel.Id, StringComparison.OrdinalIgnoreCase));
            if (refreshed is null || refreshed.Current == panel.Current) continue;
            _internalPanels[index] = refreshed;
            _shortcutTargets.Remove(panel.Id);
        }
    }

    internal (int Supported, int Applied, int Failed, int? Brightness) SetBrightnessForAllDisplays(int percent) =>
        ApplyBrightnessToMonitors(Monitors, percent, 0);

    private (int Supported, int Applied, int Failed, int? Brightness) ApplyBrightnessToMonitors(
        IEnumerable<DisplayBrightnessMonitor> monitors, int? percent, int delta)
    {
        ThrowIfDisposed();
        return ApplyBrightnessToMonitors(monitors, percent, delta, (id, target) =>
            SetBrightness(id, target, out var applied) ? applied : null);
    }

    // Absolute requests share a target; relative requests use each monitor's current value.
    internal static (int Supported, int Applied, int Failed, int? Brightness) ApplyBrightnessToMonitors(
        IEnumerable<DisplayBrightnessMonitor> monitors, int? percent, int delta, Func<string, int, int?> setBrightness) =>
        ApplyMappedBrightness(monitors, monitor => Math.Clamp(percent ?? monitor.Percent + delta, 0, 100), setBrightness);

    private static (int Supported, int Applied, int Failed, int? Brightness) ApplyMappedBrightness(
        IEnumerable<DisplayBrightnessMonitor> monitors, Func<DisplayBrightnessMonitor, int> getTarget,
        Func<string, int, int?> setBrightness)
    {
        var targets = monitors.Where(monitor => monitor.SupportsBrightness || monitor.VcpBrightness is not null).ToArray();
        if (targets.Length == 0) return (0, 0, 0, null);
        var applied = 0;
        var total = 0;
        // Some drivers share a DDC/CI transport; serialize writes to avoid dropping a sibling display's command.
        foreach (var monitor in targets)
        {
            try
            {
                if (setBrightness(monitor.Id, getTarget(monitor)) is not { } actual) continue;
                applied++;
                total += actual;
            }
            catch { /* Continue applying to the other monitors and report this display as failed. */ }
        }
        return (targets.Length, applied, targets.Length - applied,
            applied == 0 ? null : (int)Math.Round(total / (double)applied));
    }

    public bool SetFeature(string id, byte code, uint value, out uint appliedValue)
    {
        ThrowIfDisposed();
        var monitor = FindPhysicalMonitor(id);
        if (monitor is null)
        {
            appliedValue = 0;
            return false;
        }

        var feature = monitor.GetFeature(code);
        if (feature is null || !feature.IsValueSupported(value) || !SetVCPFeature(monitor.Handle, code, value))
        {
            if (feature is not null && feature.IsValueSupported(value))
            {
                Thread.Sleep(40);
                if (SetVCPFeature(monitor.Handle, code, value))
                {
                    feature.CurrentValue = value;
                    appliedValue = value;
                    return true;
                }
            }
            appliedValue = feature?.CurrentValue ?? 0;
            return false;
        }

        feature.CurrentValue = value;
        appliedValue = value;
        return true;
    }

    private PhysicalMonitor? FindPhysicalMonitor(string id) => _monitors.FirstOrDefault(monitor =>
        string.Equals(monitor.Info?.Id, id, StringComparison.OrdinalIgnoreCase));

    private static bool TryReadBrightness(IntPtr monitor, out uint minimum, out uint current, out uint maximum, int attempts)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (GetMonitorBrightness(monitor, out minimum, out current, out maximum) && maximum > minimum)
                return true;
            if (attempt + 1 < attempts) Thread.Sleep(40);
        }
        minimum = current = maximum = 0;
        return false;
    }

    private static IReadOnlyDictionary<byte, IReadOnlyList<uint>> GetCapabilities(IntPtr monitor)
    {
        if (!GetCapabilitiesStringLength(monitor, out var length) || length is < 2 or > 64 * 1024) return new Dictionary<byte, IReadOnlyList<uint>>();
        var capabilities = new StringBuilder((int)length);
        return CapabilitiesRequestAndCapabilitiesReply(monitor, capabilities, length)
            ? MonitorCapabilitiesParser.Parse(capabilities.ToString())
            : new Dictionary<byte, IReadOnlyList<uint>>();
    }

    private static MutableVcpFeature? ReadFeature(IntPtr monitor, byte code,
        IReadOnlyDictionary<byte, IReadOnlyList<uint>>? supportedCodes, int attempts = 3)
    {
        if (supportedCodes is null || !supportedCodes.TryGetValue(code, out var supportedValues))
        {
            if (code != 0x10) return null;
            supportedValues = Array.Empty<uint>();
        }
        uint current = 0, maximum = 0;
        var read = false;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (GetVCPFeatureAndVCPFeatureReply(monitor, code, out _, out current, out maximum)) { read = true; break; }
            if (attempt + 1 < attempts) Thread.Sleep(80);
        }
        if (!read) return null;
        var isContinuous = MonitorCapabilitiesParser.IsContinuousFeature(supportedValues);
        if (isContinuous && maximum == 0) return null;
        if (!isContinuous && supportedValues.Count == 0) return null;
        return new MutableVcpFeature(code, current, isContinuous ? maximum : 0, supportedValues, isContinuous);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _panelWriter?.Dispose();
        foreach (var monitor in _monitors) DestroyPhysicalMonitor(monitor.Handle);
        _monitors.Clear();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(DisplayBrightnessSession));
    }

    private sealed class PhysicalMonitor(DisplayBrightnessMonitor info, IntPtr handle, uint minimum, uint maximum, uint current,
        MutableVcpFeature? genericBrightness, MutableVcpFeature? contrast, MutableVcpFeature? volume,
        MutableVcpFeature? inputSource, MutableVcpFeature? colorPreset)
    {
        public DisplayBrightnessMonitor? Info { get; } = info;
        public IntPtr Handle { get; } = handle;
        public uint Minimum { get; } = minimum;
        public uint Maximum { get; } = maximum;
        public uint Current { get; set; } = current;
        public MutableVcpFeature? GenericBrightness { get; } = genericBrightness;
        public MutableVcpFeature? Contrast { get; } = contrast;
        public MutableVcpFeature? Volume { get; } = volume;
        public MutableVcpFeature? InputSource { get; } = inputSource;
        public MutableVcpFeature? ColorPreset { get; } = colorPreset;
        public MutableVcpFeature? GetFeature(byte code) => code switch
        {
            0x10 => GenericBrightness,
            0x12 => Contrast,
            0x14 => ColorPreset,
            0x60 => InputSource,
            0x62 => Volume,
            _ => null
        };
    }

    private sealed class MutableVcpFeature(byte code, uint currentValue, uint maximum,
        IReadOnlyList<uint> supportedValues, bool isContinuous)
    {
        public byte Code { get; } = code;
        public uint CurrentValue { get; set; } = currentValue;
        public uint Maximum { get; } = maximum;
        public IReadOnlyList<uint> SupportedValues { get; } = supportedValues;
        public bool IsContinuous { get; } = isContinuous;
        public int Percent => Maximum == 0 ? 0 : (int)Math.Round(Math.Clamp(CurrentValue, 0, Maximum) * 100d / Maximum);
        public bool IsValueSupported(uint value) => IsContinuous ? value <= Maximum : SupportedValues.Contains(value);
        public DisplayVcpFeature Snapshot() => new(Code, CurrentValue, Maximum, SupportedValues, IsContinuous);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitorInfo
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }

    [DllImport("Dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);

    [DllImport("Dxva2.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] PhysicalMonitorInfo[] physicalMonitors);

    [DllImport("Dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr monitor, out uint minimum, out uint current, out uint maximum);

    [DllImport("Dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr monitor, uint brightness);

    [DllImport("Dxva2.dll", SetLastError = true)]
    private static extern bool GetCapabilitiesStringLength(IntPtr monitor, out uint length);

    [DllImport("Dxva2.dll", EntryPoint = "CapabilitiesRequestAndCapabilitiesReply", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern bool CapabilitiesRequestAndCapabilitiesReply(IntPtr monitor, StringBuilder capabilities, uint length);

    [DllImport("Dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, out uint codeType, out uint currentValue, out uint maximumValue);

    [DllImport("Dxva2.dll", SetLastError = true)]
    private static extern bool SetVCPFeature(IntPtr monitor, byte code, uint newValue);

    [DllImport("Dxva2.dll", EntryPoint = "DestroyPhysicalMonitor", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitor(IntPtr monitor);
}
