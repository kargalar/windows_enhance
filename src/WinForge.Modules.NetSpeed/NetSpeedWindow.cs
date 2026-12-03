using System.ComponentModel;
using System.Globalization;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForge.Core;

namespace WinForge.Modules.NetSpeed;

internal sealed class NetSpeedWindow
{
    internal const string AboveTaskbar = "Görev çubuğunun üstünde";
    internal const string InsideTaskbar = "Görev çubuğunun içinde";
    internal const string SideBySide = "Yan yana";
    internal const string Stacked = "Alt alta";

    private readonly ILogger _log;
    private readonly NetworkBadge _badge = new();
    private readonly EmbeddedNetworkBadge _embedded;
    private readonly NetworkRateSampler _sampler = new();
    private readonly DispatcherTimer _sampleTimer = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _placementTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };
    private readonly List<WindowEventObserver> _observers = [];
    private NetworkRate? _rate;
    private (RateText Download, RateText Upload)? _lastText;
    private ShellNetworkSpeed? _embeddedState;
    private uint _shellProcessId;
    private int _sampleGeneration;
    private IntPtr _lastTaskbar;
    private IntPtr _lastTray;
    private int _gap;
    private int _fontSize;
    private bool _download;
    private bool _upload;
    private bool _stacked;
    private string _unit = "Otomatik";
    private bool _inside;
    private bool _enabled;
    private bool _running;
    private bool _sampling;
    private bool _placementQueued;
    private bool _subscribed;
    private bool _stopped;

    internal NetSpeedWindow(ILogger log)
    {
        _log = log;
        _embedded = new(log);
        _placementTimer.Tick += (_, _) => Reposition();
        _sampleTimer.Tick += (_, _) => Sample();
    }

    internal void ApplyOptions(int fontSize, bool download, bool upload, int trayGap,
        string unit, int intervalMs, string position, string layout)
    {
        _gap = Math.Clamp(trayGap, 0, 200);
        _unit = unit.Equals("Mbit/s", StringComparison.OrdinalIgnoreCase) ? "Mbit/s" :
            unit.Equals("MB/s", StringComparison.OrdinalIgnoreCase) ? "MB/s" : "Otomatik";
        _inside = !position.Equals(AboveTaskbar, StringComparison.OrdinalIgnoreCase);
        var wasEnabled = _enabled;
        _enabled = download || upload;
        _download = download;
        _upload = upload;
        _fontSize = Math.Clamp(fontSize, 8, 18);
        _stacked = download && upload && layout.Equals(Stacked, StringComparison.OrdinalIgnoreCase);
        _sampleTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(intervalMs, 250, 3000));
        _badge.SetLayout(_fontSize, download, upload, _stacked);
        UpdateRate();
        RefreshEmbeddedState();
        if (!_running) return;
        if (_enabled != wasEnabled)
        {
            if (_enabled) StartMonitoring();
            else StopMonitoring();
        }
        Reposition();
    }

    internal void Start()
    {
        ObjectDisposedException.ThrowIf(_stopped, this);
        if (_running) return;
        _running = true;
        if (!_enabled) return;
        StartMonitoring();
        Reposition();
    }

    private void StartMonitoring()
    {
        _badge.RefreshTheme();
        Observe(WindowEventObserver.Foreground, WindowEventObserver.Foreground);
        Observe(WindowEventObserver.ObjectDestroy, WindowEventObserver.ObjectHide);
        Observe(WindowEventObserver.ObjectLocationChange, WindowEventObserver.ObjectLocationChange);
        SystemEvents.UserPreferenceChanged += OnPreferencesChanged;
        _subscribed = true;
        _placementTimer.Start();
        _sampleTimer.Start();
        _sampleTimer.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Sample));
    }

    internal void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _running = false;
        StopMonitoring();
        _badge.Dispose();
        _embedded.Dispose();
    }

    private void StopMonitoring()
    {
        _sampleGeneration++;
        _rate = null;
        _sampler.Reset();
        _shellProcessId = 0;
        _sampleTimer.Stop();
        _placementTimer.Stop();
        if (_subscribed) SystemEvents.UserPreferenceChanged -= OnPreferencesChanged;
        _subscribed = false;
        foreach (var observer in _observers)
        {
            try { observer.Dispose(); }
            catch (Win32Exception error) { _log.Error("Görev çubuğu olayları durdurulamadı.", error); }
        }
        _observers.Clear();
    }

    private void Observe(uint first, uint last)
    {
        try { _observers.Add(new(first, last, OnWindowEvent, error => _log.Error("Görev çubuğu olayı işlenemedi.", error))); }
        catch (Win32Exception error) { _log.Error("Görev çubuğu olayları izlenemedi.", error); }
    }

    private void OnWindowEvent(WindowEventObserver.WindowEvent change)
    {
        if (!_running || !_enabled || _placementQueued ||
            (change.Kind != WindowEventObserver.Foreground && change.Window != _lastTaskbar && change.Window != _lastTray)) return;
        _placementQueued = true;
        _placementTimer.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _placementQueued = false;
            Reposition();
        }));
    }

    private void OnPreferencesChanged(object? sender, UserPreferenceChangedEventArgs args) =>
        _placementTimer.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_running && _enabled) _badge.RefreshTheme();
        }));

    private void Reposition()
    {
        if (!_running) return;
        if (_embeddedState is not null)
        {
            _badge.Hide();
            var taskbarWindow = Native.FindWindow("Shell_TrayWnd", null);
            _lastTaskbar = taskbarWindow;
            _lastTray = IntPtr.Zero;
            _shellProcessId = 0;
            if (taskbarWindow != IntPtr.Zero) Native.GetWindowThreadProcessId(taskbarWindow, out _shellProcessId);
            _ = _embedded.Update(_shellProcessId, _embeddedState);
            return;
        }

        _shellProcessId = 0;
        _ = _embedded.Update(0, null);
        if (!_enabled || TaskbarIndicatorPlacement.Find() is not { } taskbar)
        {
            _badge.Hide();
            return;
        }
        _lastTaskbar = taskbar.Handle;
        _lastTray = taskbar.TrayHandle;
        PerformanceTrace.Record("netSpeed.placementCheck", 0);
        if (TaskbarIndicatorPlacement.Calculate(taskbar, _badge.Width, _badge.Height, _gap, _inside) is not { } placement)
        {
            _badge.Hide();
            return;
        }

        _badge.Place(placement, taskbar.Handle);
    }

    private async void Sample()
    {
        if (!_running || !_enabled || _sampling) return;
        _sampling = true;
        var generation = _sampleGeneration;
        try
        {
            var (counters, timestamp) = await Task.Run(NetworkRateSampler.Read);
            if (generation != _sampleGeneration) return;
            _rate = _sampler.Observe(counters, timestamp);
            if (UpdateRate() && _embeddedState is not null)
            {
                RefreshEmbeddedState();
                _ = _embedded.Update(_shellProcessId, _embeddedState);
            }
        }
        finally
        {
            _sampling = false;
            if (generation != _sampleGeneration && _running && _enabled) Sample();
        }
    }

    private bool UpdateRate()
    {
        var culture = CultureInfo.CurrentCulture;
        var display = (RateText.Format(_rate?.Download, _unit, culture), RateText.Format(_rate?.Upload, _unit, culture));
        if (_lastText == display) return false;
        _lastText = display;
        _badge.SetRate(display.Item1, display.Item2);
        return true;
    }

    private void RefreshEmbeddedState()
    {
        static string Text(RateText rate) => rate.Unit.Length == 0 ? rate.Value : $"{rate.Value} {rate.Unit}";
        _embeddedState = _enabled && _inside && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && _lastText is { } rates
            ? new ShellNetworkSpeed(_download ? Text(rates.Download) : null, _upload ? Text(rates.Upload) : null,
                _fontSize, _gap, _stacked)
            : null;
    }
}
