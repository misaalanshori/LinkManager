using LinkManager.Hooks;
using LinkManager.Models;
using LinkManager.Network;

namespace LinkManager.Engine;

/// <summary>
/// Executes the full switch sequence when the active priority group changes:
/// update metrics → mark active flags → run hooks → hold-down cooldown.
/// </summary>
public sealed class SwitchProtocol
{
    /// <summary>Fired at the start of a switch, before metrics change. UI goes "Switching..."</summary>
    public event Action<IReadOnlyList<AdapterState>>? OnSwitchStarted;

    /// <summary>Fired after cooldown completes. UI returns to stable state.</summary>
    public event Action<IReadOnlyList<AdapterState>>? OnSwitchCompleted;

    private readonly IMetricController _metricController;
    private readonly Action<string> _log;
    private readonly TimeProvider _timeProvider;

    public SwitchProtocol(Action<string>? log = null)
        : this(DefaultMetricController.Instance, log, TimeProvider.System)
    {
    }

    internal SwitchProtocol(
        IMetricController metricController,
        Action<string>? log = null,
        TimeProvider? timeProvider = null)
    {
        _metricController = metricController;
        _log = log ?? Console.WriteLine;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Performs the group switch:
    /// 1. Announce switch to UI
    /// 2. Update all interface metrics
    /// 3. Update IsActive flags
    /// 4. Run hooks
    /// 5. Hold-down cooldown
    /// </summary>
    /// <param name="targetGroup">All healthy adapters in the new active priority group.</param>
    /// <param name="allAdapters">Every adapter (for setting fallback metrics).</param>
    /// <param name="hookRunner">Hooks to fire after metrics are set.</param>
    /// <param name="cooldownMs">Hold-down timer duration.</param>
    public async Task Execute(
        IReadOnlyList<AdapterState> targetGroup,
        IReadOnlyList<AdapterState> allAdapters,
        HookRunner hookRunner,
        int cooldownMs,
        CancellationToken ct = default,
        Action<int>? onCommitted = null)
    {
        var targetPriority = targetGroup.First().Priority;
        _log($"[Switch] Switching to priority group {targetPriority} " +
             $"({string.Join(", ", targetGroup.Select(a => a.Identifier))})");

        // Step 1: Notify UI — "Switching..."
        OnSwitchStarted?.Invoke(targetGroup);

        // Step 2: Set metrics
        // Active group → ActiveMetric (10) + normalize RouteMetric=0 (all healthy members load-balance)
        // All other present adapters → wide fallback metric (1000 + priority * 100)
        foreach (var absent in allAdapters.Where(a => a.InterfaceIndex < 0))
            absent.AppliedMetric = null;

        var metricTasks = allAdapters
            .Where(a => a.InterfaceIndex >= 0)
            .Select(async adapter =>
            {
                bool isInTargetGroup = adapter.Priority == targetPriority && adapter.IsHealthy;
                int metric = isInTargetGroup
                    ? MetricManager.ActiveMetric
                    : MetricManager.ComputeFallbackMetric(adapter.Priority);

                try
                {
                    await _metricController.SetMetricDual(adapter.InterfaceIndex, metric, ct);
                    adapter.AppliedMetric = metric;
                    _log($"[Switch] {adapter.Identifier} → metric {metric}");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log($"[Switch] Failed to set metric for {adapter.Identifier}: {ex.Message}");
                }

                if (isInTargetGroup && !string.IsNullOrWhiteSpace(adapter.DefaultGateway))
                {
                    try
                    {
                        await _metricController.NormalizeDefaultRouteMetric(
                            adapter.InterfaceIndex,
                            adapter.DefaultGateway,
                            ct);
                        _log($"[Switch] {adapter.Identifier} → default route ({adapter.DefaultGateway}) metric 0");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log($"[Switch] Failed to normalize route metric for {adapter.Identifier}: {ex.Message}");
                    }
                }
            });

        await Task.WhenAll(metricTasks);
        ct.ThrowIfCancellationRequested();

        // Step 3: Update IsActive flags and commit ActiveGroupPriority atomically with metrics
        foreach (var adapter in allAdapters)
        {
            adapter.IsActive = adapter.Priority == targetPriority && adapter.IsHealthy && adapter.IsPresent;
        }
        onCommitted?.Invoke(targetPriority);

        // Step 4: Run hooks
        ct.ThrowIfCancellationRequested();
        await hookRunner.RunAll(ct);

        // Step 5: Hold-down cooldown — prevents rapid re-switching while OS stabilizes
        _log($"[Switch] Holding down for {cooldownMs}ms...");
        await Task.Delay(TimeSpan.FromMilliseconds(cooldownMs), _timeProvider, ct);

        _log($"[Switch] Cooldown complete. Active group: {targetPriority}");
        OnSwitchCompleted?.Invoke(targetGroup);
    }
}
