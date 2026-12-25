using System.Diagnostics;
using LinkManager.Configuration;
using LinkManager.Engine;
using Xunit;

namespace LinkManager.Tests;

public sealed class PauseAndForceReevaluateTests
{
    [Fact]
    public async Task ForceReevaluate_RestoresUnhealthyAdapterInSinglePass()
    {
        var runtime = new FakeAdapterRuntime();
        runtime.Set("eth0", "192.168.1.10", 1);
        runtime.Set("wifi", "192.168.2.10", 2);

        bool eth0Healthy = false;
        var prober = new FakeProber((ip, _, _) => Task.FromResult(ip == "192.168.1.10" ? eth0Healthy : true));

        var config = new AppConfig
        {
            Adapters = new List<AdapterProfileConfig>
            {
                new() { Identifier = "eth0", Priority = 0 },
                new() { Identifier = "wifi", Priority = 1 }
            },
            PollIntervalMs = 5000,
            OfflinePollIntervalMs = 5000,
            SwitchCooldownMs = 0,
            FailThreshold = 3,
            RestoreThreshold = 5,
            OfflineRestoreThreshold = 2
        };

        var onBackup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backOnPrimary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var engine = new LinkEngine(
            config,
            runtime,
            _ => prober,
            new FakeMetricController(),
            () => new FakeNetworkChangeSource());

        engine.OnStateChanged += () =>
        {
            if (engine.ActiveGroupPriority == 1)
                onBackup.TrySetResult();
            if (onBackup.Task.IsCompleted && engine.ActiveGroupPriority == 0 && engine.Adapters[0].IsHealthy)
                backOnPrimary.TrySetResult();
        };

        engine.Start();
        await onBackup.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Primary recovers — without ForceReevaluate it would take 5 × 5s = 25s
        eth0Healthy = true;
        int callsBeforeForce = prober.CallCount;
        var sw = Stopwatch.StartNew();
        engine.ForceReevaluate();

        await backOnPrimary.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        engine.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"ForceReevaluate took too long: {sw.Elapsed}");
        // Only one probe per present adapter (no double-poll loop)
        Assert.Equal(2, prober.CallCount - callsBeforeForce);
    }

    [Fact]
    public async Task PauseAndResume_HaltsProbing_WakesImmediately_AndResetsStaleFailureCounters()
    {
        var runtime = new FakeAdapterRuntime();
        runtime.Set("eth0", "192.168.1.10", 1);

        bool probeOk = true;

        var config = new AppConfig
        {
            Adapters = new List<AdapterProfileConfig>
            {
                new() { Identifier = "eth0", Priority = 0 }
            },
            PollIntervalMs = 5000,
            OfflinePollIntervalMs = 5000,
            SwitchCooldownMs = 0,
            FailThreshold = 2,
            RestoreThreshold = 2,
            OfflineRestoreThreshold = 1
        };

        var primaryReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFailCounted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedProbeDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        int probesAfterResume = 0;
        var trackingProber = new FakeProber((_, _, _) =>
        {
            if (firstFailCounted.Task.IsCompleted && !resumedProbeDone.Task.IsCompleted)
            {
                if (Interlocked.Increment(ref probesAfterResume) >= 1)
                    resumedProbeDone.TrySetResult();
            }
            return Task.FromResult(probeOk);
        });

        using var engine = new LinkEngine(
            config,
            runtime,
            _ => trackingProber,
            new FakeMetricController(),
            () => new FakeNetworkChangeSource());

        engine.OnStateChanged += () =>
        {
            if (engine.ActiveGroupPriority == 0 && engine.Adapters[0].IsHealthy)
                primaryReady.TrySetResult();
        };

        engine.Start();
        await primaryReady.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Inject 1 failure (FailThreshold is 2, so still healthy with ConsecutiveFailures == 1)
        probeOk = false;
        engine.ForceReevaluate(); // Wait — ForceReevaluate uses override=1, so instead pause directly after confirming normal fail counter
        await Task.Delay(100);
        // After ForceReevaluate with probeOk=false, adapter became unhealthy — recover it first cleanly
        probeOk = true;
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnStateChanged += () =>
        {
            if (engine.ActiveGroupPriority == 0 && engine.Adapters[0].IsHealthy)
                recovered.TrySetResult();
        };
        engine.ForceReevaluate();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Now pause and verify no probes occur during pause
        engine.SetPaused(true);
        Assert.True(engine.IsPaused);
        int countWhilePaused = trackingProber.CallCount;
        await Task.Delay(250);
        Assert.Equal(countWhilePaused, trackingProber.CallCount);

        // Simulate stale pre-pause failure counter to verify resume clears it on the loop thread
        engine.Adapters[0].ConsecutiveFailures = 1;
        firstFailCounted.TrySetResult();

        // Resume — must wake immediately (well under 5000ms PollIntervalMs)
        probeOk = false;
        var sw = Stopwatch.StartNew();
        engine.SetPaused(false);
        await resumedProbeDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();
        await Task.Delay(80);

        engine.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Resume took too long: {sw.Elapsed}");
        // Stale ConsecutiveFailures was cleared on resume, so 1 failure must NOT hit FailThreshold (2)
        Assert.True(engine.Adapters[0].IsHealthy);
        Assert.Equal(1, engine.Adapters[0].ConsecutiveFailures);
    }
}
