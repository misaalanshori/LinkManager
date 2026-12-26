using System.Collections.Concurrent;
using System.Net;
using LinkManager.Engine;

namespace LinkManager.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now;
    private readonly List<ManualTimer> _timers = new();
    private readonly object _lock = new();

    public ManualTimeProvider(DateTimeOffset? start = null)
    {
        _now = start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock) return _now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        List<ManualTimer> toFire = new();
        lock (_lock)
        {
            _now = _now.Add(delta);
            foreach (var timer in _timers.ToArray())
            {
                if (timer.IsDue(_now))
                    toFire.Add(timer);
            }
        }

        foreach (var timer in toFire)
            timer.Fire(_now);
    }

    private void Track(ManualTimer timer)
    {
        lock (_lock)
        {
            if (!_timers.Contains(timer))
                _timers.Add(timer);
        }
    }

    private void Untrack(ManualTimer timer)
    {
        lock (_lock) _timers.Remove(timer);
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private DateTimeOffset _due = DateTimeOffset.MaxValue;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;
        private bool _disposed;

        public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        public bool IsDue(DateTimeOffset now) => !_disposed && _due <= now;

        public void Fire(DateTimeOffset now)
        {
            object? state;
            lock (_owner._lock)
            {
                if (_disposed || _due > now) return;
                state = _state;
                _due = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                    ? DateTimeOffset.MaxValue
                    : now.Add(_period);
            }
            _callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._lock)
            {
                if (_disposed) return false;
                _period = period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    _due = DateTimeOffset.MaxValue;
                    _owner.Untrack(this);
                }
                else
                {
                    _due = _owner._now.Add(dueTime <= TimeSpan.Zero ? TimeSpan.Zero : dueTime);
                    _owner.Track(this);
                }
                return true;
            }
        }

        public void Dispose()
        {
            lock (_owner._lock)
            {
                _disposed = true;
                _due = DateTimeOffset.MaxValue;
                _owner.Untrack(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class FakeAdapterRuntime : IAdapterRuntime
{
    private readonly ConcurrentDictionary<string, ResolvedAdapterInfo> _map = new(StringComparer.OrdinalIgnoreCase);

    public void Set(
        string identifier,
        string? ip,
        int ifIndex,
        string? name = null,
        IReadOnlyList<IPAddress>? dns = null,
        string? gateway = null)
    {
        _map[identifier] = new ResolvedAdapterInfo(ip, name ?? identifier, ifIndex, dns ?? Array.Empty<IPAddress>(), gateway);
    }

    public void SetAbsent(string identifier)
    {
        _map[identifier] = new ResolvedAdapterInfo(null, null, -1, Array.Empty<IPAddress>());
    }

    public ResolvedAdapterInfo Resolve(string identifier)
        => _map.TryGetValue(identifier, out var info)
            ? info
            : new ResolvedAdapterInfo(null, null, -1, Array.Empty<IPAddress>());
}

internal sealed class FakeProber : IConnectivityProber
{
    private readonly Func<string, int, CancellationToken, Task<bool>> _handler;

    public int CallCount => Volatile.Read(ref _callCount);
    private int _callCount;

    public FakeProber(Func<string, int, CancellationToken, Task<bool>> handler)
    {
        _handler = handler;
    }

    public async Task<bool> CheckConnectivity(
        string sourceIp,
        int interfaceIndex = -1,
        IReadOnlyList<IPAddress>? dnsServers = null,
        CancellationToken ct = default)
    {
        Interlocked.Increment(ref _callCount);
        return await _handler(sourceIp, interfaceIndex, ct);
    }
}

internal sealed class FakeMetricController : IMetricController
{
    public ConcurrentQueue<(int InterfaceIndex, int Metric)> SetCalls { get; } = new();
    public ConcurrentQueue<int> ResetCalls { get; } = new();
    public ConcurrentQueue<(int InterfaceIndex, string Gateway)> NormalizeRouteCalls { get; } = new();
    public Func<int, int, CancellationToken, Task>? OnSetMetric { get; set; }
    public Func<int, CancellationToken, Task>? OnReset { get; set; }
    public Func<int, string, CancellationToken, Task>? OnNormalizeRoute { get; set; }

    public async Task SetMetricDual(int interfaceIndex, int metric, CancellationToken ct = default)
    {
        SetCalls.Enqueue((interfaceIndex, metric));
        if (OnSetMetric != null)
            await OnSetMetric(interfaceIndex, metric, ct);
    }

    public async Task ResetToAutomatic(int interfaceIndex, CancellationToken ct = default)
    {
        ResetCalls.Enqueue(interfaceIndex);
        if (OnReset != null)
            await OnReset(interfaceIndex, ct);
    }

    public async Task NormalizeDefaultRouteMetric(int interfaceIndex, string gateway, CancellationToken ct = default)
    {
        NormalizeRouteCalls.Enqueue((interfaceIndex, gateway));
        if (OnNormalizeRoute != null)
            await OnNormalizeRoute(interfaceIndex, gateway, ct);
    }
}

internal sealed class FakeNetworkChangeSource : INetworkChangeSource
{
    public event Action? NetworkChanged;
    public bool IsDisposed { get; private set; }

    public void RaiseChange() => NetworkChanged?.Invoke();

    public void Dispose() => IsDisposed = true;
}
