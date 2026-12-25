using System.Net;
using LinkManager.Configuration;
using LinkManager.Engine;
using LinkManager.Models;
using LinkManager.Network;
using LinkManager.UI;
using Xunit;

namespace LinkManager.Tests;

public sealed class UiProjectionAndEdgeCaseTests
{
    [Theory]
    [InlineData(true, false, 0, 0, IconRenderer.SystemState.Paused)]
    [InlineData(false, true, 1, 1, IconRenderer.SystemState.Switching)]
    [InlineData(false, false, -1, 1, IconRenderer.SystemState.AllDead)]
    [InlineData(false, false, 1, 1, IconRenderer.SystemState.PrimaryActive)]
    [InlineData(false, false, 10, 10, IconRenderer.SystemState.PrimaryActive)]
    [InlineData(false, false, 11, 10, IconRenderer.SystemState.BackupActive)]
    public void ComputeSystemState_UsesConfiguredPrimaryPriority(
        bool isPaused,
        bool isCoolingDown,
        int activePriority,
        int primaryPriority,
        IconRenderer.SystemState expected)
    {
        var actual = TrayIcon.ComputeSystemState(isPaused, isCoolingDown, activePriority, primaryPriority);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task PresenceFlipOnUnhealthyAdapter_FiresStateChanged_WithoutMetricWrites()
    {
        var runtime = new FakeAdapterRuntime();
        runtime.Set("eth0", "192.168.1.10", 1);

        var metrics = new FakeMetricController();
        var config = new AppConfig
        {
            Adapters = new List<AdapterProfileConfig>
            {
                new() { Identifier = "eth0", Priority = 0 }
            },
            PollIntervalMs = 250,
            OfflinePollIntervalMs = 250,
            SwitchCooldownMs = 0,
            FailThreshold = 2,
            RestoreThreshold = 5,
            OfflineRestoreThreshold = 2
        };

        var bootstrapDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unpluggedNotified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repluggedNotified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var engine = new LinkEngine(
            config,
            runtime,
            _ => new FakeProber((_, _, _) => Task.FromResult(false)),
            metrics,
            () => new FakeNetworkChangeSource());

        engine.OnStateChanged += () =>
        {
            if (!bootstrapDone.Task.IsCompleted)
            {
                bootstrapDone.TrySetResult();
                return;
            }

            if (!unpluggedNotified.Task.IsCompleted && !engine.Adapters[0].IsPresent)
            {
                unpluggedNotified.TrySetResult();
                return;
            }

            if (unpluggedNotified.Task.IsCompleted && engine.Adapters[0].IsPresent)
                repluggedNotified.TrySetResult();
        };

        engine.Start();
        await bootstrapDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(metrics.SetCalls);

        runtime.SetAbsent("eth0");
        await unpluggedNotified.Task.WaitAsync(TimeSpan.FromSeconds(3));

        runtime.Set("eth0", "192.168.1.20", 1);
        await repluggedNotified.Task.WaitAsync(TimeSpan.FromSeconds(3));

        engine.Stop();

        Assert.Empty(metrics.SetCalls);
    }

    [Fact]
    public async Task AdapterDnsResolver_HandlesIpv4AndIpv6LiteralsWithoutNetwork()
    {
        var sourceIp = IPAddress.Parse("127.0.0.1");

        var ipv4 = await AdapterDnsResolver.ResolveIpv4Async("1.1.1.1", sourceIp, -1, null, 500, CancellationToken.None);
        Assert.Equal(IPAddress.Parse("1.1.1.1"), ipv4);

        var ipv6 = await AdapterDnsResolver.ResolveIpv4Async("2606:4700:4700::1111", sourceIp, -1, null, 500, CancellationToken.None);
        Assert.Null(ipv6);
    }

    [Fact]
    public void HealthEvaluator_EnforcesMinSuccessIntervalWithTimeProvider()
    {
        var time = new ManualTimeProvider();
        var evaluator = new HealthEvaluator(failThreshold: 2, restoreThreshold: 3, timeProvider: time);
        var adapter = new AdapterState { Identifier = "eth0", Priority = 0, IsPresent = true, IsHealthy = false };
        var spacing = TimeSpan.FromMilliseconds(3750);

        // First success always counts
        Assert.False(evaluator.Evaluate(adapter, probeSuccess: true, minSuccessInterval: spacing));
        Assert.Equal(1, adapter.ConsecutiveSuccesses);

        // Too soon — must NOT increment
        time.Advance(TimeSpan.FromMilliseconds(1000));
        Assert.False(evaluator.Evaluate(adapter, probeSuccess: true, minSuccessInterval: spacing));
        Assert.Equal(1, adapter.ConsecutiveSuccesses);

        // After spacing elapses — counts (2/3)
        time.Advance(TimeSpan.FromMilliseconds(3000));
        Assert.False(evaluator.Evaluate(adapter, probeSuccess: true, minSuccessInterval: spacing));
        Assert.Equal(2, adapter.ConsecutiveSuccesses);

        // Too soon again — must NOT increment
        time.Advance(TimeSpan.FromMilliseconds(2000));
        Assert.False(evaluator.Evaluate(adapter, probeSuccess: true, minSuccessInterval: spacing));
        Assert.Equal(2, adapter.ConsecutiveSuccesses);

        // After spacing elapses — restores (3/3)
        time.Advance(TimeSpan.FromMilliseconds(2000));
        Assert.True(evaluator.Evaluate(adapter, probeSuccess: true, minSuccessInterval: spacing));
        Assert.True(adapter.IsHealthy);
        Assert.Equal(3, adapter.ConsecutiveSuccesses);
    }
}
