using LinkManager.Configuration;
using LinkManager.Engine;
using LinkManager.Hooks;
using LinkManager.Models;
using LinkManager.Network;
using Xunit;

namespace LinkManager.Tests;

public sealed class MetricRoutingTests
{
    [Fact]
    public void ComputeFallbackMetric_LeavesLargeHeadroomAboveCommonWindowsRouteMetrics()
    {
        Assert.Equal(10, MetricManager.ActiveMetric);
        Assert.Equal(1000, MetricManager.ComputeFallbackMetric(0));
        Assert.Equal(1100, MetricManager.ComputeFallbackMetric(1));
        Assert.Equal(1200, MetricManager.ComputeFallbackMetric(2));
        Assert.Equal(1000, MetricManager.ComputeFallbackMetric(-5));
        Assert.Equal(9999, MetricManager.ComputeFallbackMetric(500));

        // Even with a large OS RouteMetric (e.g., 512), active beats fallback P0 strictly
        Assert.True(MetricManager.ActiveMetric + 512 < MetricManager.ComputeFallbackMetric(0));
    }

    [Fact]
    public async Task SwitchProtocol_SetsActiveMetricNormalizesRouteMetricAndSetsWideFallbackMetric()
    {
        var metrics = new FakeMetricController();
        var primary = new AdapterState
        {
            Identifier = "vEthernet (VMSwitch)",
            Priority = 0,
            IsPresent = true,
            IsHealthy = true,
            InterfaceIndex = 22,
            DefaultGateway = "192.168.0.1"
        };
        var backup = new AdapterState
        {
            Identifier = "Ethernet 27",
            Priority = 1,
            IsPresent = true,
            IsHealthy = false,
            InterfaceIndex = 91,
            DefaultGateway = "192.168.120.1"
        };

        var protocol = new SwitchProtocol(metrics);
        await protocol.Execute(
            new[] { primary },
            new[] { primary, backup },
            new HookRunner(new List<HookConfig>()),
            cooldownMs: 0);

        var sets = metrics.SetCalls.ToArray();
        Assert.Contains((22, MetricManager.ActiveMetric), sets);
        Assert.Contains((91, 1100), sets);

        var normalizes = metrics.NormalizeRouteCalls.ToArray();
        Assert.Single(normalizes);
        Assert.Equal((22, "192.168.0.1"), normalizes[0]);
    }

    [Fact]
    public async Task LinkEngine_NewlyPluggedInBackupAdapter_ImmediatelyReceivesFallbackMetricWhilePrimaryStaysActive()
    {
        var runtime = new FakeAdapterRuntime();
        runtime.Set("vEthernet (VMSwitch)", "192.168.0.7", 22, gateway: "192.168.0.1");
        runtime.SetAbsent("Ethernet 27");

        var metrics = new FakeMetricController();
        var config = new AppConfig
        {
            Adapters = new List<AdapterProfileConfig>
            {
                new() { Identifier = "vEthernet (VMSwitch)", Priority = 0 },
                new() { Identifier = "Ethernet 27", Priority = 1 }
            },
            PollIntervalMs = 5000,
            OfflinePollIntervalMs = 1500,
            SwitchCooldownMs = 0,
            FailThreshold = 5,
            RestoreThreshold = 10,
            OfflineRestoreThreshold = 2
        };

        var primaryReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backupMetricApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        metrics.OnSetMetric = (ifIndex, metric, _) =>
        {
            if (ifIndex == 91 && metric == 1100)
                backupMetricApplied.TrySetResult();
            return Task.CompletedTask;
        };

        var netEvents = new FakeNetworkChangeSource();
        using var engine = new LinkEngine(
            config,
            runtime,
            _ => new FakeProber((_, _, _) => Task.FromResult(true)),
            metrics,
            () => netEvents,
            networkChangeDebounceMs: 20);

        engine.OnStateChanged += () =>
        {
            if (engine.ActiveGroupPriority == 0 && engine.Adapters[0].IsActive)
                primaryReady.TrySetResult();
        };

        engine.Start();
        await primaryReady.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Plug in backup adapter (USB tether) with a brand-new interface index while primary stays active
        runtime.Set("Ethernet 27", "192.168.120.134", 91, gateway: "192.168.120.1");
        netEvents.RaiseChange();

        await backupMetricApplied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        engine.Stop();

        Assert.Equal(0, engine.ActiveGroupPriority);
        Assert.True(engine.Adapters[0].IsActive);
        Assert.False(engine.Adapters[1].IsActive);
        Assert.Contains((91, 1100), metrics.SetCalls.ToArray());
    }
}
