using LinkManager.Configuration;
using LinkManager.Engine;
using LinkManager.Hooks;
using LinkManager.Models;
using Xunit;

namespace LinkManager.Tests;

public sealed class StateInvariantTests
{
    [Fact]
    public async Task LoadBalancedGroup_UnpluggingOneMember_ClearsItsIsActiveFlag()
    {
        var runtime = new FakeAdapterRuntime();
        runtime.Set("eth0", "192.168.1.10", 1);
        runtime.Set("eth1", "192.168.1.11", 2);

        var metrics = new FakeMetricController();
        var config = new AppConfig
        {
            Adapters = new List<AdapterProfileConfig>
            {
                new() { Identifier = "eth0", Priority = 0 },
                new() { Identifier = "eth1", Priority = 0 }
            },
            PollIntervalMs = 250,
            OfflinePollIntervalMs = 250,
            SwitchCooldownMs = 0,
            FailThreshold = 2,
            RestoreThreshold = 2,
            OfflineRestoreThreshold = 1
        };

        var bothActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eth1Cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var engine = new LinkEngine(
            config,
            runtime,
            _ => new FakeProber((_, _, _) => Task.FromResult(true)),
            metrics,
            () => new FakeNetworkChangeSource());

        engine.OnStateChanged += () =>
        {
            var a0 = engine.Adapters[0];
            var a1 = engine.Adapters[1];
            if (a0.IsActive && a1.IsActive)
                bothActive.TrySetResult();
            if (bothActive.Task.IsCompleted && !a1.IsPresent && !a1.IsActive && a0.IsActive)
                eth1Cleared.TrySetResult();
        };

        engine.Start();
        await bothActive.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Unplug eth1 (now InterfaceIndex == -1, IsPresent == false)
        runtime.SetAbsent("eth1");
        await eth1Cleared.Task.WaitAsync(TimeSpan.FromSeconds(3));

        engine.Stop();

        Assert.True(engine.Adapters[0].IsActive);
        Assert.False(engine.Adapters[1].IsPresent);
        Assert.False(engine.Adapters[1].IsHealthy);
        Assert.False(engine.Adapters[1].IsActive);
        Assert.Equal(0, engine.ActiveGroupPriority);
    }

    [Fact]
    public void HealthEvaluator_BootstrapOverrides_DoNotMutateConfiguredThresholds()
    {
        var evaluator = new HealthEvaluator(failThreshold: 3, restoreThreshold: 5);
        var adapter = new AdapterState { Identifier = "eth0", Priority = 0, IsPresent = true };

        // Simulate bootstrap with per-call override (1, 1)
        bool changed = evaluator.Evaluate(adapter, probeSuccess: true, restoreThresholdOverride: 1, failThresholdOverride: 1);
        Assert.True(changed);
        Assert.True(adapter.IsHealthy);

        // Stored thresholds must remain (3, 5)
        Assert.Equal(3, evaluator.FailThreshold);
        Assert.Equal(5, evaluator.RestoreThreshold);

        // A single subsequent failure without override must NOT flip IsHealthy to false
        Assert.False(evaluator.Evaluate(adapter, probeSuccess: false));
        Assert.True(adapter.IsHealthy);
        Assert.False(evaluator.Evaluate(adapter, probeSuccess: false));
        Assert.True(adapter.IsHealthy);
        Assert.True(evaluator.Evaluate(adapter, probeSuccess: false));
        Assert.False(adapter.IsHealthy);
    }

    [Fact]
    public async Task SwitchProtocol_CancelledDuringMetricUpdate_DoesNotCommitActiveGroupPriority()
    {
        var metrics = new FakeMetricController();
        var metricStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        metrics.OnSetMetric = async (_, _, ct) =>
        {
            metricStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        };

        var adapter = new AdapterState
        {
            Identifier = "eth0",
            Priority = 0,
            IsPresent = true,
            IsHealthy = true,
            InterfaceIndex = 1,
            IsActive = false
        };

        int activePriority = -1;
        var protocol = new SwitchProtocol(metrics);
        var hookRunner = new HookRunner(new List<HookConfig>());

        var execTask = protocol.Execute(
            new[] { adapter },
            new[] { adapter },
            hookRunner,
            cooldownMs: 1000,
            ct: cts.Token,
            onCommitted: p => activePriority = p);

        await metricStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execTask);

        // ActiveGroupPriority and IsActive must both remain uncommitted
        Assert.Equal(-1, activePriority);
        Assert.False(adapter.IsActive);
    }
}
