using System.IO;
using WinForge.Core;

namespace WinForge.Modules.NetSpeed;

internal sealed class EmbeddedNetworkBadge(ILogger log) : IDisposable
{
    private ShellDiagnosticsBroker.Lease? _lease;
    private Task _operation = Task.CompletedTask;
    private uint _processId;
    private ShellNetworkSpeed? _published;
    private long _retryAt;
    private bool _disposed;

    internal void Update(ShellNetworkSpeed? state)
    {
        if (_disposed || !_operation.IsCompleted) return;
        if (state is null)
        {
            if (_lease is not null) _operation = Task.Run(Release);
            return;
        }

        var taskbar = Native.FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero) return;
        Native.GetWindowThreadProcessId(taskbar, out var processId);
        if (processId == 0) return;

        var sameProcess = processId == _processId;
        if (sameProcess && (_published == state && _lease?.Session.IsConnected == true ||
            Environment.TickCount64 < _retryAt)) return;
        _operation = Task.Run(() => Publish(processId, state));
    }

    private void Publish(uint processId, ShellNetworkSpeed state)
    {
        try
        {
            if (processId != _processId || _lease?.Session.IsConnected != true)
            {
                Release();
                _processId = processId;
                _lease = ShellDiagnosticsBroker.Acquire(processId, Path.Combine(AppContext.BaseDirectory, "native"));
            }
            _lease.SetNetworkSpeed(state);
            _published = state;
            _retryAt = 0;
        }
        catch (Exception error)
        {
            _retryAt = Environment.TickCount64 + 5000;
            log.Error("İnternet hızı göstergesi görev çubuğuna eklenemedi.", error);
            Release();
        }
    }

    private void Release()
    {
        var lease = _lease;
        _lease = null;
        _published = null;
        try { lease?.Dispose(); }
        catch (Exception error) { log.Error("İnternet hızı göstergesi görev çubuğundan kaldırılamadı.", error); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = _operation.ContinueWith(_ => Release(), TaskScheduler.Default);
    }
}
