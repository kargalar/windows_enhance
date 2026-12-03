using WinForge.Core;

namespace WinForge.Modules.Extras;

// The worker owns the native handles and serializes writes, including on shared DDC/CI buses.
internal sealed class DisplayBrightnessWorker(Action<DisplayBrightnessWorker, DisplayBrightnessWorker.Result> completed,
    Action<Exception> discoveryFailed, Func<DisplayBrightnessSession> discover) : IDisposable
{
    internal sealed record Request(BrightnessSteps? Steps, string? MonitorId, int Percent, long Version = 0)
    {
        internal bool IsSchedule => Steps is null && MonitorId is null;
    }

    internal sealed record Result(Request Request, int Revision, int Connected, int Supported, int Applied, int Failed,
        int? Percent, IReadOnlyList<BrightnessOverlayMonitor> Monitors, Exception? Error = null);

    private readonly object _sync = new();
    private readonly LinkedList<Request> _pending = new();
    private bool _running;
    private bool _prepare;
    private bool _disposed;
    private int _revision;
    private DisplayBrightnessSession? _session;
    private int _sessionRevision;
    private long _lastOperation;

    internal bool IsCurrent(int revision)
    {
        lock (_sync) return !_disposed && revision == _revision;
    }

    internal void Invalidate(bool prepare, bool discardShortcutSteps = false)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _revision++;
            _prepare = prepare;
            // Display IDs from an old overlay can refer to a different monitor after a reconnect.
            for (var node = _pending.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.MonitorId is not null || (discardShortcutSteps && node.Value.Steps is not null))
                    _pending.Remove(node);
                node = next;
            }
            Start();
        }
    }

    internal void Adjust(int delta)
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_pending.Last is { Value.Steps: { } steps } last)
                last.Value = last.Value with { Steps = steps.Append(delta) };
            else
                _pending.AddLast(new Request(BrightnessSteps.Empty.Append(delta), null, 0));
            Start();
        }
    }

    internal void Set(string? monitorId, int percent, int? revision = null, long version = 0)
    {
        lock (_sync)
        {
            if (_disposed || (revision.HasValue && revision.Value != _revision)) return;
            if (_pending.Last is { Value.Steps: null } last && last.Value.MonitorId == monitorId)
                last.Value = last.Value with { Percent = percent, Version = version };
            else
                _pending.AddLast(new Request(null, monitorId, percent, version));
            Start();
        }
    }

    private void Start()
    {
        if (_running) return;
        _running = true;
        _ = Task.Run(Drain);
    }

    private void Drain()
    {
        while (true)
        {
            Request? request;
            bool prepare;
            int revision;
            lock (_sync)
            {
                revision = _revision;
                request = _pending.First?.Value;
                prepare = _prepare;
                if (request is null && !prepare && _sessionRevision == revision)
                {
                    _running = false;
                    return;
                }
                _prepare = false;
            }

            if (_sessionRevision != revision)
            {
                _session?.Dispose();
                _session = null;
                _sessionRevision = revision;
            }
            if (request is null && !prepare) continue;

            var dequeued = false;
            try
            {
                // Keep accepting and combining input during discovery and readback.
                if (_session is null || (prepare && request is null))
                {
                    using var measurement = PerformanceTrace.Measure("display.brightness.discovery");
                    var discovered = discover();
                    _session?.Dispose();
                    _session = discovered;
                    _lastOperation = Environment.TickCount64;
                }
                if (request is not null && Environment.TickCount64 - _lastOperation >= 5000)
                {
                    if (!_session.HasCurrentTopology())
                    {
                        Invalidate(prepare: true);
                        continue;
                    }
                    if (request.Steps is not null) _session.RefreshShortcutBrightness();
                }

                lock (_sync)
                {
                    if (revision != _revision) continue;
                    request = _pending.First?.Value;
                    if (request is not null)
                    {
                        _pending.RemoveFirst();
                        dequeued = true;
                    }
                }
                if (request is null) continue;

                using var write = PerformanceTrace.Measure("display.brightness.apply");
                var result = Apply(_session, request, revision);
                _lastOperation = Environment.TickCount64;
                completed(this, result);
                if (_session.ShouldRetryDiscovery(result.Failed > 0))
                {
                    lock (_sync)
                    {
                        // Give queued input priority over recovery for a partial discovery.
                        if (_revision == revision && _pending.Count == 0)
                            _prepare = true;
                    }
                }
            }
            catch (Exception exception)
            {
                if (!dequeued && request is null && _session is not null)
                {
                    // Recovery failed, but the current session can still serve queued input.
                    discoveryFailed(exception);
                    continue;
                }
                if (!dequeued)
                {
                    lock (_sync)
                    {
                        if (revision != _revision) continue;
                        request = _pending.First?.Value;
                        if (request is not null) _pending.RemoveFirst();
                    }
                }
                if (request is null) discoveryFailed(exception);
                else completed(this, new(request, revision, 0, 0, 0, 0, null, [], exception));
            }
        }
    }

    private static Result Apply(DisplayBrightnessSession session, Request request, int revision)
    {
        (int Supported, int Applied, int Failed, int? Brightness) outcome;
        if (request.Steps is { } steps)
            outcome = session.ApplyShortcutBrightness(steps);
        else if (request.MonitorId is { } id)
            outcome = session.SetBrightness(id, request.Percent, out var applied) ? (1, 1, 0, applied) : (1, 0, 1, null);
        else
            outcome = session.SetBrightnessForAllDisplays(request.Percent);

        var monitors = session.Monitors.Where(monitor => monitor.SupportsBrightness || monitor.VcpBrightness is not null)
            .Select(monitor => new BrightnessOverlayMonitor(monitor.Id, monitor.Name, monitor.Percent)).ToArray();
        return new(request, revision, session.ConnectedDisplayCount, outcome.Supported, outcome.Applied, outcome.Failed,
            outcome.Brightness, monitors);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _revision++;
            _prepare = false;
            _pending.Clear();
            Start();
        }
    }
}
