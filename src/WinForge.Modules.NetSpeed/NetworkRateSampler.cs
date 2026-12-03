using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;

namespace WinForge.Modules.NetSpeed;

internal readonly record struct AdapterCounters(long Received, long Sent);
internal readonly record struct NetworkRate(double Download, double Upload);

internal sealed class NetworkRateSampler
{
    private Dictionary<string, AdapterCounters> _previous = [];
    private long _lastTimestamp;

    internal void Reset()
    {
        _previous.Clear();
        _lastTimestamp = 0;
    }

    internal NetworkRate? Observe(Dictionary<string, AdapterCounters> current, long timestamp)
    {
        var previous = _previous;
        var elapsed = Stopwatch.GetElapsedTime(_lastTimestamp, timestamp).TotalSeconds;
        _previous = current;
        _lastTimestamp = timestamp;
        if (elapsed is <= 0 or > 10) return null;

        double received = 0, sent = 0;
        var comparable = false;
        foreach (var (id, counters) in current)
        {
            if (!previous.TryGetValue(id, out var old) ||
                counters.Received < old.Received || counters.Sent < old.Sent) continue;

            received += counters.Received - old.Received;
            sent += counters.Sent - old.Sent;
            comparable = true;
        }
        return comparable ? new(received / elapsed, sent / elapsed) : null;
    }

    internal static (Dictionary<string, AdapterCounters> Counters, long Timestamp) Read()
    {
        Dictionary<string, AdapterCounters> counters = [];
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up ||
                        adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                    var stats = adapter.GetIPStatistics();
                    var received = stats.BytesReceived;
                    var sent = stats.BytesSent;
                    if (received >= 0 && sent >= 0) counters[adapter.Id] = new(received, sent);
                }
                catch (NetworkInformationException)
                {
                    // A disappearing adapter gets a new baseline on its next successful read.
                }
            }
        }
        catch (NetworkInformationException)
        {
            counters.Clear();
        }
        return (counters, Stopwatch.GetTimestamp());
    }
}

internal readonly record struct RateText(string Value, string Unit)
{
    private const double Kilobyte = 1024;
    private const double Megabyte = Kilobyte * 1024;
    private const double Gigabyte = Megabyte * 1024;

    internal static RateText Format(double? bytesPerSecond, string unit, CultureInfo culture)
    {
        if (bytesPerSecond is not { } bytes) return new("–", "");

        var (value, suffix) = unit switch
        {
            "Mbit/s" => (bytes * 8 / 1_000_000, "Mbit/s"),
            "MB/s" => (bytes / Megabyte, "MB/s"),
            _ when bytes >= Gigabyte => (bytes / Gigabyte, "GB/s"),
            _ when bytes >= Megabyte => (bytes / Megabyte, "MB/s"),
            _ when bytes >= Kilobyte => (bytes / Kilobyte, "KB/s"),
            _ => (bytes, "B/s")
        };
        var format = suffix == "B/s" || value >= 1000 ? "0" : value >= 100 ? "0.0" : "0.00";
        return new(value.ToString(format, culture), suffix);
    }
}
