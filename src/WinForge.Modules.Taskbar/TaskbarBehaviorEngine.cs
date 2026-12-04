using System.Diagnostics;
using System.IO;
using System.Windows;
using WinForge.Core;

namespace WinForge.Modules.Taskbar;

internal sealed class TaskbarBehaviorEngine : ITweakModule, IAsyncTweakModule
{
    internal TaskbarBehaviorEngine() { }
    private IModuleContext? _context;
    private GlobalMouseHook? _hook;
    private volatile bool _middleClickClose;
    private volatile bool _middleClickMute;
    private volatile bool _scrollVolume;
    private int _volumeStep = 2;
    private const int ClickMovementTolerance = 8;
    private volatile bool _middleButtonCaptured;
    private POINT _middleDownPoint;
    private int _pendingVolumeSteps;
    private int _volumeUpdateQueued;
    private int _activationGeneration;
    private ShellDiagnosticsBroker.Lease? _diagnostics;
    private uint _diagnosticsProcessId;
    private IReadOnlyList<ShellVisualNode> _shellTree = [];

    public string Id => "taskbar";
    public string Name => "Taskbar Araçları";
    public string Category => "Taskbar";
    public string Description => "Görev çubuğundaki fare hareketleriyle pencereleri kapatır veya sesi değiştirir.";
    public string? Warning => null;
    public bool IsActive { get; private set; }

    public IReadOnlyList<SettingDescriptor> Settings { get; } = new[]
    {
        new SettingDescriptor
        {
            Key = "middle-click-close",
            Label = "Orta tuşla pencereyi kapat",
            Kind = SettingKind.Toggle,
            Default = true,
            Section = "Fare",
            Description = "Taskbar'daki bir düğmeye orta tuşla tıklandığında o pencereyi kapatır."
        },
        new SettingDescriptor
        {
            Key = "middle-click-mute",
            Label = "Boş görev çubuğunda orta tuşla sessiz",
            Kind = SettingKind.Toggle,
            Default = false,
            Section = "Fare",
            Description = "Yalnızca boş olduğu doğrulanan görev çubuğu alanında ana sesi açar veya kapatır; uygulama ve sistem düğmelerini etkilemez."
        },
        new SettingDescriptor
        {
            Key = "scroll-volume",
            Label = "Taskbar üzerinde tekerlekle ses",
            Kind = SettingKind.Toggle,
            Default = true,
            Section = "Fare",
            Description = "İmleç taskbar üzerindeyken fare tekerleği ana ses düzeyini değiştirir."
        },
        new SettingDescriptor
        {
            Key = "volume-step",
            Label = "Ses adımı (%)",
            Kind = SettingKind.Number,
            Default = 2,
            Min = 1,
            Max = 10,
            Section = "Fare"
        },
    };

    public void Initialize(IModuleContext context) => _context = context;

    public void Activate()
    {
        if (_context is null) throw new InvalidOperationException("Modül başlatılmadı.");

        ReadSettings();

        Interlocked.Increment(ref _activationGeneration);
        UpdateMouseHook();
        IsActive = true;
        if (_middleClickClose || _middleClickMute)
            _ = Task.Run(() =>
            {
                try { ReadShellTree(); }
                catch (Exception exception) { _context?.Log.Error("Görev çubuğu düğme bilgileri hazırlanamadı.", exception); }
            });
    }

    public void Deactivate()
    {
        RestoreState()?.Dispose();
    }

    public Task ActivateAsync() { Activate(); return Task.CompletedTask; }
    public Task ApplyAsync() { Apply(); return Task.CompletedTask; }

    public Task DeactivateAsync()
    {
        var diagnostics = RestoreState();
        return diagnostics is null ? Task.CompletedTask : Task.Run(diagnostics.Dispose);
    }

    private ShellDiagnosticsBroker.Lease? RestoreState()
    {
        IsActive = false;
        Interlocked.Increment(ref _activationGeneration);
        _middleButtonCaptured = false;
        Volatile.Write(ref _shellTree, []);
        Interlocked.Exchange(ref _pendingVolumeSteps, 0);
        _hook?.Dispose();
        _hook = null;
        return Interlocked.Exchange(ref _diagnostics, null);
    }

    public void Apply()
    {
        ReadSettings();
        if (IsActive) UpdateMouseHook();
    }

    private void ReadSettings()
    {
        var settings = _context!.Settings;
        _middleClickClose = settings.GetBool("middle-click-close", true);
        _middleClickMute = settings.GetBool("middle-click-mute", false);
        _scrollVolume = settings.GetBool("scroll-volume", true);
        _volumeStep = Math.Clamp(settings.GetInt("volume-step", 2), 1, 10);
    }

    private void UpdateMouseHook()
    {
        if (!_middleClickClose && !_middleClickMute && !_scrollVolume && !_middleButtonCaptured)
        {
            _hook?.Dispose();
            _hook = null;
            return;
        }
        if (_hook is not null) return;
        var hook = new GlobalMouseHook
        {
            EventFilter = FilterMouseInput,
            ErrorHandler = exception => _context?.Log.Error("Görev çubuğu fare geri çağrısı başarısız.", exception)
        };
        hook.Install(Native.WM_MBUTTONDOWN, Native.WM_MBUTTONUP, Native.WM_MOUSEWHEEL);
        _hook = hook;
        _context?.Log.Info("Taskbar kancası kuruldu.");
    }

    private bool FilterMouseInput(GlobalMouseHook.Input input)
    {
        if (!IsActive) return false;
        if (input.Message == Native.WM_MBUTTONUP)
        {
            if (!_middleButtonCaptured) return false;
            var point = input.Point;
            var activate = (_middleClickClose || _middleClickMute) &&
                Math.Abs(point.X - _middleDownPoint.X) <= ClickMovementTolerance &&
                Math.Abs(point.Y - _middleDownPoint.Y) <= ClickMovementTolerance &&
                ShellTaskbar.IsTaskbarPoint(point);
            _middleButtonCaptured = false;
            var generation = Volatile.Read(ref _activationGeneration);
            var foreground = Native.GetForegroundWindow();
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsActive || generation != Volatile.Read(ref _activationGeneration)) return;
                UpdateMouseHook();
                if (activate && Native.GetForegroundWindow() == foreground)
                    _ = HandleMiddleClickAsync(point, generation);
            }));
            return true;
        }
        if (input.Message == Native.WM_MBUTTONDOWN && (_middleClickClose || _middleClickMute) && ShellTaskbar.IsTaskbarPoint(input.Point) &&
            (_middleClickClose || ShellTaskbar.ResolveVisualHit(input.Point, Volatile.Read(ref _shellTree)).Kind == ShellTaskbar.HitKind.EmptyArea))
        {
            _middleDownPoint = input.Point;
            _middleButtonCaptured = true;
            return true;
        }
        if (input.Message != Native.WM_MOUSEWHEEL || !_scrollVolume || input.WheelDelta == 0 || !ShellTaskbar.IsTaskbarPoint(input.Point))
            return false;
        QueueVolumeStep(input.WheelDelta);
        return true;
    }

    private async Task HandleMiddleClickAsync(POINT point, int generation)
    {
        var foreground = Native.GetForegroundWindow();
        try
        {
            var hit = await ShellTaskbar.HitTestAsync(point, ReadShellTree);
            if (!IsActive || generation != Volatile.Read(ref _activationGeneration) || Native.GetForegroundWindow() != foreground) return;
            if (hit.Kind == ShellTaskbar.HitKind.Unavailable)
            {
                _context?.Notify("Görev çubuğu düğme bilgileri henüz hazır değil.");
                return;
            }
            if (hit.Kind == ShellTaskbar.HitKind.EmptyArea && _middleClickMute)
            {
                VolumeService.SetMutedFromFlyout(!VolumeService.IsMuted());
                ShowVolumeOsd(VolumeService.Current());
                return;
            }
            if (!_middleClickClose || hit.Kind != ShellTaskbar.HitKind.ApplicationButton) return;
            if (hit.Target is not { } target || !ShellTaskbar.IsCurrentTarget(target))
            {
                _context?.Notify("Bu düğmede tek bir pencere belirlenemedi.");
                return;
            }
            if (!Native.PostMessage(target.Handle, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                throw new InvalidOperationException("Pencereye kapatma isteği gönderilemedi.");
            _context?.Notify($"Kapatma isteği gönderildi: {target.Title}");
        }
        catch (Exception exception)
        {
            _context?.Log.Error("Görev çubuğu orta tuş eylemi başarısız.", exception);
            _context?.Notify("Görev çubuğu eylemi uygulanamadı.");
        }
    }

    private IReadOnlyList<ShellVisualNode> ReadShellTree()
    {
        var generation = Volatile.Read(ref _activationGeneration);
        if (!IsActive) return [];
        var taskbar = Native.FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero) return [];
        Native.GetWindowThreadProcessId(taskbar, out var processId);
        var diagnostics = Volatile.Read(ref _diagnostics);
        if (diagnostics is null || _diagnosticsProcessId != processId || !diagnostics.Session.IsConnected)
        {
            var lease = ShellDiagnosticsBroker.Acquire(processId, Path.Combine(AppContext.BaseDirectory, "native"));
            var previous = Interlocked.Exchange(ref _diagnostics, lease);
            previous?.Dispose();
            _diagnosticsProcessId = processId;
            diagnostics = lease;
            if (!IsActive || generation != Volatile.Read(ref _activationGeneration))
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _diagnostics, null, lease), lease)) lease.Dispose();
                return [];
            }
        }
        var nodes = diagnostics.Session.ReadVisualTree();
        Volatile.Write(ref _shellTree, nodes);
        return nodes;
    }

    private void QueueVolumeStep(int delta)
    {
        Interlocked.Add(ref _pendingVolumeSteps, delta > 0 ? _volumeStep : -_volumeStep);
        if (Interlocked.Exchange(ref _volumeUpdateQueued, 1) != 0) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            Interlocked.Exchange(ref _volumeUpdateQueued, 0);
            Interlocked.Exchange(ref _pendingVolumeSteps, 0);
            return;
        }
        var generation = Volatile.Read(ref _activationGeneration);
        dispatcher.BeginInvoke(() =>
        {
            if (!IsActive || generation != Volatile.Read(ref _activationGeneration)) return;
            Interlocked.Exchange(ref _volumeUpdateQueued, 0);
            var steps = Interlocked.Exchange(ref _pendingVolumeSteps, 0);
            if (steps == 0) return;
            try
            {
                var percent = VolumeService.StepFromFlyout(steps);
                ShowVolumeOsd(percent);
            }
            catch (Exception exception) { _context?.Log.Error("Ses düzeyi değiştirilemedi.", exception); }
        });
    }

    private void ShowVolumeOsd(int percent)
    {
        var isMuted = VolumeService.IsMuted();
        if (_context is IAudioVolumeOverlayContext overlay)
            overlay.ShowAudioVolume(percent, isMuted);
        else
            _context?.Notify(isMuted ? $"Ses kapalı · {percent}%" : $"Ses: {percent}%");
    }
}
