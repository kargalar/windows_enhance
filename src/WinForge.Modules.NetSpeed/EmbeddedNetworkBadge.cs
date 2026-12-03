using System.IO;
using WinForge.Core;

namespace WinForge.Modules.NetSpeed;

internal sealed class EmbeddedNetworkBadge(ILogger log, Func<uint, EmbeddedNetworkBadge.IConnection> connect) : IDisposable
{
    private readonly record struct Request(uint ProcessId, ShellNetworkSpeed? State);

    internal interface IConnection : IDisposable
    {
        bool IsConnected { get; }
        void Publish(ShellNetworkSpeed state);
    }

    private sealed class Connection(uint processId) : IConnection
    {
        private readonly ShellDiagnosticsBroker.Lease _lease =
            ShellDiagnosticsBroker.Acquire(processId, Path.Combine(AppContext.BaseDirectory, "native"));

        public bool IsConnected => _lease.Session.IsConnected;
        public void Publish(ShellNetworkSpeed state) => _lease.SetNetworkSpeed(state);
        public void Dispose() => _lease.Dispose();
    }

    private readonly object _gate = new();
    private Request _requested;
    private IConnection? _connection;
    private Task _operation = Task.CompletedTask;
    private uint _processId;
    private ShellNetworkSpeed? _published;
    private long _retryAt;
    private bool _disposed;

    internal EmbeddedNetworkBadge(ILogger log) : this(log, processId => new Connection(processId)) { }

    internal Task Update(uint processId, ShellNetworkSpeed? state)
    {
        lock (_gate)
        {
            if (_disposed) return _operation;
            _requested = processId == 0 || state is null ? default : new Request(processId, state);
            Schedule();
            return _operation;
        }
    }

    private void Schedule()
    {
        if (!_operation.IsCompleted) return;
        if (_requested.State is null ? _processId == 0 :
            _requested.ProcessId == _processId && (Environment.TickCount64 < _retryAt ||
                _published == _requested.State && _connection?.IsConnected == true)) return;
        _operation = Task.Run(Reconcile);
    }

    private void Reconcile()
    {
        while (true)
        {
            Request request;
            lock (_gate) request = _requested;

            if (request.State is null)
            {
                Release();
                _processId = 0;
                _retryAt = 0;
            }
            else if (request.ProcessId != _processId || Environment.TickCount64 >= _retryAt)
            {
                Publish(request.ProcessId, request.State);
            }

            lock (_gate)
            {
                if (_requested != request) continue;
                _operation = Task.CompletedTask;
                return;
            }
        }
    }

    private void Publish(uint processId, ShellNetworkSpeed state)
    {
        try
        {
            if (processId != _processId || _connection?.IsConnected != true)
            {
                Release();
                _processId = processId;
                _connection = connect(processId);
                _retryAt = 0;
            }
            // Connecting can take longer than a rate or placement change.
            lock (_gate)
                if (_requested != new Request(processId, state)) return;
            if (_published == state) return;
            _connection.Publish(state);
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
        var connection = _connection;
        _connection = null;
        _published = null;
        try { connection?.Dispose(); }
        catch (Exception error) { log.Error("İnternet hızı göstergesi görev çubuğundan kaldırılamadı.", error); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _requested = default;
            Schedule();
        }
    }
}
