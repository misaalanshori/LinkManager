using System.Diagnostics;
using System.Net.NetworkInformation;
using LinkManager.Configuration;
using LinkManager.Hooks;
using LinkManager.Models;
using LinkManager.Network;

namespace LinkManager.Engine;

/// <summary>
/// Core state machine. Runs a background loop that:
/// 1. Resolves adapters from the OS
/// 2. Probes connectivity (ICMP + HTTP) through each adapter's source IP
/// 3. Applies hysteresis to determine health
/// 4. Switches the active priority group when needed
/// 5. Resets metrics to defaults when all adapters are dead
/// </summary>
public sealed class LinkEngine : IDisposable
{
    internal enum EngineLifecycleState
    {
        Created,
        Running,
        Stopped,
        Disposed
    }

    // ── Events ────────────────────────────────────────────────────────────────

    /// <summary>Fired whenever any adapter state changes (health, presence, active).</summary>
    public event Action? OnStateChanged;

    /// <summary>Fired when a group switch begins. Arg = new target group.</summary>
    public event Action<IReadOnlyList<AdapterState>>? OnSwitchStarted;

    /// <summary>Fired after cooldown when a group switch completes.</summary>
    public event Action<IReadOnlyList<AdapterState>>? OnSwitchCompleted;

    /// <summary>Log messages from the engine and all subsystems.</summary>
    public event Action<string>? OnLog;

    /// <summary>Fired after a config reload has been applied.</summary>
    public event Action<AppConfig>? OnConfigReloaded;

    // ── Public state ──────────────────────────────────────────────────────────

    /// <summary>Live snapshot of all adapter states.</summary>
    public IReadOnlyList<AdapterState> Adapters => _adapters;

    internal EngineLifecycleState LifecycleState
    {
        get { lock (_lifecycleLock) return _lifecycleState; }
    }

    /// <summary>
    /// Priority number of the currently active group, or -1 if all adapters are dead.
    /// </summary>
    public int ActiveGroupPriority { get; private set; } = -1;

    /// <summary>
    /// Lowest configured priority number (primary group), or 0 if no adapters are configured.
    /// </summary>
    public int PrimaryGroupPriority { get; private set; }

    /// <summary>True while the hold-down cooldown is in progress after a switch.</summary>
    public bool IsCoolingDown { get; private set; }

    /// <summary>
    /// True when polling is paused (no metric changes, no probing).
    /// Controlled via <see cref="SetPaused"/>.
    /// </summary>
    public bool IsPaused => Volatile.Read(ref _isPaused) == 1;

    /// <summary>UTC timestamp of the most recent completed poll tick.</summary>
    public DateTimeOffset? LastPollAtUtc { get; private set; }

    /// <summary>UTC timestamp of the most recent committed group switch.</summary>
    public DateTimeOffset? LastSwitchAtUtc { get; private set; }

    public int FailThreshold => _config.FailThreshold;
    public int RestoreThreshold => _config.RestoreThreshold;
    public int OfflineRestoreThreshold => _config.OfflineRestoreThreshold;
    public int PollIntervalMs => _config.PollIntervalMs;
    public int OfflinePollIntervalMs => _config.OfflinePollIntervalMs;

    /// <summary>
    /// Returns a thread-safe snapshot of up to the 20 most recent timestamped log lines.
    /// </summary>
    public IReadOnlyList<string> GetRecentLogs()
    {
        lock (_logLock)
            return _recentLogs.ToList();
    }

    // ── Private fields ────────────────────────────────────────────────────────

    private List<AdapterState> _adapters = new();
    private AppConfig _config;

    private readonly IAdapterRuntime _adapterRuntime;
    private readonly Func<AppConfig, IConnectivityProber> _proberFactory;
    private readonly IMetricController _metricController;
    private readonly Func<INetworkChangeSource> _networkChangeSourceFactory;
    private readonly TimeProvider _timeProvider;
    private readonly int _networkChangeDebounceMs;

    private IConnectivityProber _probe = null!;       // set by RebuildFromConfig in ctor
    private HealthEvaluator _healthEvaluator = null!; // set by RebuildFromConfig in ctor
    private SwitchProtocol _switchProtocol = null!;   // set by RebuildFromConfig in ctor
    private HookRunner _hookRunner = null!;            // set by RebuildFromConfig in ctor

    private readonly object _lifecycleLock = new();
    private EngineLifecycleState _lifecycleState = EngineLifecycleState.Created;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    // Wakeup signal to interrupt poll sleep on OS network changes or ForceReevaluate
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly object _networkEventLock = new();
    private System.Threading.Timer? _networkDebounceTimer;
    private INetworkChangeSource? _networkChangeSource;
    private bool _networkEventsSubscribed;

    private readonly object _logLock = new();
    private readonly Queue<string> _recentLogs = new();
    private const int MaxRecentLogs = 20;

    // Signal ForceReevaluate and post-pause counter reset safely to the loop thread
    private int _isPaused;
    private int _forceReevaluateFlag;
    private int _resetCountersFlag;

    // ── Constructor ───────────────────────────────────────────────────────────

    public LinkEngine(AppConfig config)
        : this(
            config,
            DefaultAdapterRuntime.Instance,
            null,
            DefaultMetricController.Instance,
            () => new SystemNetworkChangeSource(),
            TimeProvider.System,
            500)
    {
    }

    internal LinkEngine(
        AppConfig config,
        IAdapterRuntime adapterRuntime,
        Func<AppConfig, IConnectivityProber>? proberFactory,
        IMetricController metricController,
        Func<INetworkChangeSource> networkChangeSourceFactory,
        TimeProvider? timeProvider = null,
        int networkChangeDebounceMs = 500)
    {
        _adapterRuntime = adapterRuntime;
        _proberFactory = proberFactory ?? (cfg => new ConnectivityProbe(
            cfg.TestEndpoints,
            cfg.HttpTestEndpoints,
            cfg.ProbeTimeoutMs,
            cfg.ProbeQuorum,
            cfg.EnableIcmpProbe,
            Log));
        _metricController = metricController;
        _networkChangeSourceFactory = networkChangeSourceFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _networkChangeDebounceMs = networkChangeDebounceMs;

        _config = config.Normalize(Log);
        RebuildFromConfig(_config);
    }

    // ── Control ───────────────────────────────────────────────────────────────

    /// <summary>Starts the background polling loop.</summary>
    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_lifecycleState is EngineLifecycleState.Running or EngineLifecycleState.Disposed)
                return;

            StartUnlocked();
        }

        Log("[Engine] Started.");
    }

    /// <summary>Gracefully stops the polling loop.</summary>
    public void Stop()
    {
        bool stopped = false;
        lock (_lifecycleLock)
        {
            if (_lifecycleState != EngineLifecycleState.Running)
                return;

            Log("[Engine] Stopping...");
            StopUnlocked();
            _lifecycleState = EngineLifecycleState.Stopped;
            stopped = true;
        }

        if (stopped)
            Log("[Engine] Stopped.");
    }

    /// <summary>
    /// Pauses or resumes the polling loop safely.
    /// Resuming wakes the loop immediately and clears stale pre-pause counters on the loop thread.
    /// </summary>
    public void SetPaused(bool paused)
    {
        int newValue = paused ? 1 : 0;
        int prevValue = Interlocked.Exchange(ref _isPaused, newValue);
        if (prevValue == newValue)
            return;

        if (!paused)
        {
            Log("[Engine] Resumed — resetting stale counters and probing immediately.");
            Interlocked.Exchange(ref _resetCountersFlag, 1);
            SignalWake();
        }
        else
        {
            Log("[Engine] Paused.");
        }

        OnStateChanged?.Invoke();
    }

    /// <summary>
    /// Requests an immediate single-pass re-evaluation on the loop thread without mutating
    /// adapter state from the caller thread.
    /// </summary>
    public void ForceReevaluate()
    {
        if (IsPaused)
        {
            Log("[Engine] Force re-evaluate ignored while paused.");
            return;
        }

        Log("[Engine] Force re-evaluate requested.");
        Interlocked.Exchange(ref _forceReevaluateFlag, 1);
        SignalWake();
    }

    /// <summary>
    /// Applies a new config (e.g., after hot-reload from FileSystemWatcher).
    /// Serialized with Start/Stop/Dispose; never resurrects a Stopped or Disposed engine.
    /// </summary>
    public void ReloadConfig(AppConfig newConfig)
    {
        AppConfig appliedConfig;
        lock (_lifecycleLock)
        {
            if (_lifecycleState == EngineLifecycleState.Disposed)
                return;

            Log("[Engine] Config reloaded — rebuilding.");
            bool wasRunning = _lifecycleState == EngineLifecycleState.Running;

            if (wasRunning)
                StopUnlocked();

            appliedConfig = newConfig.Normalize(Log);
            _config = appliedConfig;
            RebuildFromConfig(appliedConfig);

            if (wasRunning)
                StartUnlocked();
        }

        OnConfigReloaded?.Invoke(appliedConfig);
        OnStateChanged?.Invoke();
    }

    private void StartUnlocked()
    {
        lock (_networkEventLock)
        {
            if (!_networkEventsSubscribed)
            {
                _networkChangeSource = _networkChangeSourceFactory();
                _networkChangeSource.NetworkChanged += OnNetworkChanged;
                _networkEventsSubscribed = true;
            }
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => RunLoop(token));
        _lifecycleState = EngineLifecycleState.Running;
    }

    private void StopUnlocked()
    {
        lock (_networkEventLock)
        {
            if (_networkEventsSubscribed)
            {
                if (_networkChangeSource != null)
                {
                    _networkChangeSource.NetworkChanged -= OnNetworkChanged;
                    _networkChangeSource.Dispose();
                    _networkChangeSource = null;
                }
                _networkEventsSubscribed = false;
            }

            _networkDebounceTimer?.Dispose();
            _networkDebounceTimer = null;
        }

        var cts = _cts;
        var loopTask = _loopTask;
        _cts = null;
        _loopTask = null;

        if (cts != null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (loopTask != null)
        {
            try { loopTask.Wait(TimeSpan.FromSeconds(10)); }
            catch (AggregateException) { }
        }

        if (loopTask == null || loopTask.IsCompleted)
            cts?.Dispose();
    }

    // ── Main loop ─────────────────────────────────────────────────────────────

    private async Task RunLoop(CancellationToken ct)
    {
        bool isFirstIteration = true;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (IsPaused)
                {
                    await _wakeSignal.WaitAsync(_config.PollIntervalMs, ct);
                    continue;
                }

                // Consume forced re-evaluation / post-resume counter reset safely on the loop thread
                bool isForced = Interlocked.Exchange(ref _forceReevaluateFlag, 0) == 1;
                bool resetCounters = Interlocked.Exchange(ref _resetCountersFlag, 0) == 1;
                if (isForced || resetCounters)
                {
                    foreach (var a in _adapters)
                        a.ResetCounters();
                }

                // ── Step 1: Resolve all adapters from live OS state ──────────
                bool displayChanged = false;
                bool adapterTopologyChanged = false;
                var prevFailures = new Dictionary<AdapterState, int>(_adapters.Count);
                foreach (var adapter in _adapters)
                {
                    bool prevPresent = adapter.IsPresent;
                    string? prevIp = adapter.CurrentIp;
                    string? prevName = adapter.InterfaceName;
                    int prevInterfaceIndex = adapter.InterfaceIndex;
                    prevFailures[adapter] = adapter.ConsecutiveFailures;

                    var info = _adapterRuntime.Resolve(adapter.Identifier);
                    adapter.CurrentIp = info.CurrentIp;
                    adapter.IsPresent = info.CurrentIp != null;
                    adapter.InterfaceIndex = info.InterfaceIndex;
                    adapter.InterfaceName = info.InterfaceName;
                    adapter.DnsServers = info.DnsServers;
                    adapter.DefaultGateway = info.DefaultGateway;

                    if ((!prevPresent && adapter.IsPresent) ||
                        (adapter.InterfaceIndex >= 0 && adapter.InterfaceIndex != prevInterfaceIndex))
                    {
                        adapterTopologyChanged = true;
                    }

                    if (adapter.IsPresent != prevPresent ||
                        !string.Equals(adapter.CurrentIp, prevIp, StringComparison.Ordinal) ||
                        !string.Equals(adapter.InterfaceName, prevName, StringComparison.Ordinal))
                    {
                        displayChanged = true;
                    }

                    if (!adapter.IsPresent)
                    {
                        adapter.AppliedMetric = null;
                        adapter.LastProbeDurationMs = null;
                        adapter.LastProbeSucceeded = null;
                    }
                }

                // ── Step 2: Probe present adapters in parallel ───────────────
                var presentAdapters = _adapters.Where(a => a.IsPresent).ToList();
                var probeTasks = presentAdapters.Select(async adapter =>
                {
                    var sw = Stopwatch.StartNew();
                    bool result = await _probe.CheckConnectivity(
                        adapter.CurrentIp!,
                        adapter.InterfaceIndex,
                        adapter.DnsServers,
                        ct);
                    sw.Stop();
                    adapter.LastProbeDurationMs = sw.ElapsedMilliseconds;
                    adapter.LastProbeSucceeded = result;
                    adapter.LastProbeAtUtc = _timeProvider.GetUtcNow();
                    return (adapter, result);
                });
                var results = await Task.WhenAll(probeTasks);

                // ── Step 3: Apply hysteresis ─────────────────────────────────
                // On bootstrap or forced re-evaluate, use override threshold=1 without mutating evaluator state
                bool bootstrap = isFirstIteration;
                isFirstIteration = false;
                bool singlePass = bootstrap || isForced;

                bool isAllDead = ActiveGroupPriority < 0;
                int? failOverride = singlePass ? 1 : null;
                int? restoreOverride = singlePass
                    ? 1
                    : (isAllDead
                        ? Math.Clamp(_config.OfflineRestoreThreshold, 1, Math.Max(1, _config.RestoreThreshold))
                        : null);
                TimeSpan? minSuccessSpacing = (!singlePass && !isAllDead)
                    ? TimeSpan.FromMilliseconds(_config.PollIntervalMs * 0.75)
                    : null;

                bool anyChanged = false;
                foreach (var (adapter, success) in results)
                    anyChanged |= _healthEvaluator.Evaluate(adapter, success, restoreOverride, minSuccessSpacing, failOverride);

                foreach (var absent in _adapters.Where(a => !a.IsPresent))
                    anyChanged |= _healthEvaluator.Evaluate(absent, false, restoreOverride, minSuccessSpacing, failOverride);

                if (singlePass)
                    anyChanged = true; // always reconcile metrics on bootstrap / forced re-evaluate

                // ── Step 4: Determine best group ─────────────────────────────
                // Group adapters by priority, find lowest-priority group with ≥1 healthy member
                var bestGroup = _adapters
                    .Where(a => a.IsHealthy)
                    .GroupBy(a => a.Priority)
                    .OrderBy(g => g.Key)
                    .FirstOrDefault();

                // ── Step 5: Handle all-dead state ────────────────────────────
                if (bestGroup == null)
                {
                    if (ActiveGroupPriority != -1 || bootstrap)
                    {
                        Log("[Engine] ALL adapters dead — resetting metrics to automatic.");
                        ActiveGroupPriority = -1;
                        foreach (var a in _adapters)
                        {
                            a.IsActive = false;
                            a.AppliedMetric = null;
                            if (a.InterfaceIndex >= 0)
                            {
                                try { await _metricController.ResetToAutomatic(a.InterfaceIndex, ct); }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception ex) { Log($"[Engine] Reset failed: {ex.Message}"); }
                            }
                        }
                        anyChanged = true;
                    }
                }
                // ── Step 6: Switch if group changed ──────────────────────────
                else if (bestGroup.Key != ActiveGroupPriority)
                {
                    int newPriority = bestGroup.Key;
                    Log($"[Engine] Group change: {ActiveGroupPriority} → {newPriority}");

                    IsCoolingDown = true;
                    OnStateChanged?.Invoke();

                    try
                    {
                        await _switchProtocol.Execute(
                            bestGroup.ToList(),
                            _adapters,
                            _hookRunner,
                            _config.SwitchCooldownMs,
                            ct,
                            committedPriority =>
                            {
                                ActiveGroupPriority = committedPriority;
                                LastSwitchAtUtc = _timeProvider.GetUtcNow();
                            });
                    }
                    finally
                    {
                        IsCoolingDown = false;
                    }

                    anyChanged = true;
                }
                // ── Step 7: Within-group member or topology change refresh ───
                else if (anyChanged || adapterTopologyChanged)
                {
                    // Same group, but membership changed or a backup adapter was plugged in / re-enumerated.
                    // Re-apply metrics so newly appeared adapters immediately get fallback metrics.
                    await RefreshGroupMetrics(bestGroup.ToList(), ct);
                }

                LastPollAtUtc = _timeProvider.GetUtcNow();

                if (anyChanged || displayChanged || _adapters.Any(a => a.IsPresent && !a.IsHealthy && a.ConsecutiveFailures != prevFailures[a]))
                    OnStateChanged?.Invoke();

                // ── Wait for next tick ───────────────────────────────────────
                int delayMs = ActiveGroupPriority < 0
                    ? Math.Clamp(_config.OfflinePollIntervalMs, 500, Math.Max(500, _config.PollIntervalMs))
                    : _config.PollIntervalMs;

                await _wakeSignal.WaitAsync(delayMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"[Engine] Unhandled error in loop: {ex.Message}");
                // Don't crash — wait one interval and try again
                try { await Task.Delay(_config.PollIntervalMs, ct); } catch { break; }
            }
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Re-applies metrics for the current active group when membership changes
    /// (e.g., one adapter in a load-balanced group fails) without triggering a full switch.
    /// </summary>
    private async Task RefreshGroupMetrics(List<AdapterState> currentGroupHealthy, CancellationToken ct)
    {
        int activePriority = ActiveGroupPriority;

        // Update IsActive for ALL adapters first, including unplugged ones (InterfaceIndex < 0)
        foreach (var adapter in _adapters)
        {
            adapter.IsActive = adapter.Priority == activePriority && adapter.IsHealthy && adapter.IsPresent;
            if (adapter.InterfaceIndex < 0)
                adapter.AppliedMetric = null;
        }

        var tasks = _adapters
            .Where(a => a.InterfaceIndex >= 0)
            .Select(async adapter =>
            {
                int metric = adapter.IsActive
                    ? MetricManager.ActiveMetric
                    : MetricManager.ComputeFallbackMetric(adapter.Priority);
                try
                {
                    await _metricController.SetMetricDual(adapter.InterfaceIndex, metric, ct);
                    adapter.AppliedMetric = metric;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Log($"[Engine] Metric refresh failed for {adapter.Identifier}: {ex.Message}"); }

                if (adapter.IsActive && !string.IsNullOrWhiteSpace(adapter.DefaultGateway))
                {
                    try
                    {
                        await _metricController.NormalizeDefaultRouteMetric(
                            adapter.InterfaceIndex,
                            adapter.DefaultGateway,
                            ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Log($"[Engine] Route metric normalize failed for {adapter.Identifier}: {ex.Message}");
                    }
                }
            });
        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Rebuilds all subsystems from a fresh config. Called on startup and config reload.
    /// </summary>
    private void RebuildFromConfig(AppConfig config)
    {
        _adapters = config.Adapters.Select(c => new AdapterState
        {
            Identifier = c.Identifier,
            Priority = c.Priority
        }).ToList();

        _probe = _proberFactory(config);

        _healthEvaluator = new HealthEvaluator(config.FailThreshold, config.RestoreThreshold, _timeProvider);
        _hookRunner = new HookRunner(config.Hooks, Log, config.HookTimeoutMs);

        _switchProtocol = new SwitchProtocol(_metricController, Log, _timeProvider);
        _switchProtocol.OnSwitchStarted += group => OnSwitchStarted?.Invoke(group);
        _switchProtocol.OnSwitchCompleted += group => OnSwitchCompleted?.Invoke(group);

        PrimaryGroupPriority = _adapters.Count > 0 ? _adapters.Min(a => a.Priority) : 0;
        ActiveGroupPriority = -1;
        LastPollAtUtc = null;
        LastSwitchAtUtc = null;
        IsCoolingDown = false;
        Interlocked.Exchange(ref _forceReevaluateFlag, 0);
        Interlocked.Exchange(ref _resetCountersFlag, 0);
    }

    private void SignalWake()
    {
        try
        {
            if (_wakeSignal.CurrentCount == 0)
                _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signaled — ignore
        }
        catch (ObjectDisposedException)
        {
            // Engine is disposing — ignore
        }
    }

    private void OnNetworkChanged()
    {
        lock (_networkEventLock)
        {
            if (!_networkEventsSubscribed) return;
            _networkDebounceTimer?.Dispose();
            _networkDebounceTimer = new System.Threading.Timer(
                OnNetworkChangeDebounced,
                null,
                _networkChangeDebounceMs,
                Timeout.Infinite);
        }
    }

    private void OnNetworkChangeDebounced(object? state)
    {
        if (IsPaused || IsCoolingDown) return;

        var cts = _cts;
        if (cts == null) return;
        try
        {
            if (cts.IsCancellationRequested) return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (ActiveGroupPriority < 0)
        {
            Log("[Engine] Network change detected while offline — probing immediately.");
            SignalWake();
            return;
        }

        // While online, only wake if a configured adapter actually changed state
        var adapters = _adapters;
        foreach (var adapter in adapters)
        {
            var info = _adapterRuntime.Resolve(adapter.Identifier);
            bool isPresent = info.CurrentIp != null;

            if (isPresent != adapter.IsPresent ||
                !string.Equals(info.CurrentIp, adapter.CurrentIp, StringComparison.Ordinal) ||
                info.InterfaceIndex != adapter.InterfaceIndex)
            {
                Log("[Engine] Configured adapter change detected — re-evaluating.");
                SignalWake();
                return;
            }
        }
    }

    private void Log(string message)
    {
        var stamped = $"[{_timeProvider.GetLocalNow():HH:mm:ss}] {message}";
        lock (_logLock)
        {
            _recentLogs.Enqueue(stamped);
            while (_recentLogs.Count > MaxRecentLogs)
                _recentLogs.Dequeue();
        }
        OnLog?.Invoke(message);
    }

    // ── IDisposable ───────────────────────────────────────────────────────────

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_lifecycleState == EngineLifecycleState.Disposed)
                return;

            if (_lifecycleState == EngineLifecycleState.Running)
                StopUnlocked();

            _lifecycleState = EngineLifecycleState.Disposed;
        }

        _wakeSignal.Dispose();
    }
}
