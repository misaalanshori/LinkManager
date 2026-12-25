using System.Diagnostics;
using LinkManager.Configuration;
using LinkManager.Engine;
using LinkManager.Hooks;
using Xunit;

namespace LinkManager.Tests;

public sealed class ProductionHardeningTests
{
    [Fact]
    public async Task ProcessHook_TimesOutAndKillsHungProcess_WithoutThrowing()
    {
        var logs = new List<string>();
        var hook = new ProcessHook("ping.exe", "-n 10 127.0.0.1", logs.Add, timeoutMs: 300);

        var sw = Stopwatch.StartNew();
        await hook.ExecuteAsync();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Hook timeout took too long: {sw.Elapsed}");
        Assert.Contains(logs, l => l.Contains("TIMEOUT"));
    }

    [Fact]
    public async Task ForceReevaluate_WhilePaused_DoesNotArmSinglePassOverrideOnResume()
    {
        var runtime = new FakeAdapterRuntime();
        runtime.Set("eth0", "192.168.1.10", 1);

        bool probeOk = true;
        var resumedProbeDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool afterResume = false;

        var prober = new FakeProber((_, _, _) =>
        {
            if (afterResume)
                resumedProbeDone.TrySetResult();
            return Task.FromResult(probeOk);
        });

        var config = new AppConfig
        {
            Adapters = new List<AdapterProfileConfig>
            {
                new() { Identifier = "eth0", Priority = 0 }
            },
            PollIntervalMs = 5000,
            OfflinePollIntervalMs = 5000,
            SwitchCooldownMs = 0,
            FailThreshold = 3,
            RestoreThreshold = 5,
            OfflineRestoreThreshold = 2
        };

        using var engine = new LinkEngine(
            config,
            runtime,
            _ => prober,
            new FakeMetricController(),
            () => new FakeNetworkChangeSource());

        engine.OnStateChanged += () =>
        {
            if (engine.ActiveGroupPriority == 0 && engine.Adapters[0].IsHealthy)
                ready.TrySetResult();
        };

        engine.Start();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));

        engine.SetPaused(true);
        // Must be ignored while paused
        engine.ForceReevaluate();

        // Resume with a single failure — if ForceReevaluate had remained armed,
        // failThresholdOverride=1 would immediately flip eth0 unhealthy.
        probeOk = false;
        afterResume = true;
        engine.SetPaused(false);
        await resumedProbeDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(80);

        engine.Stop();

        Assert.True(engine.Adapters[0].IsHealthy);
        Assert.Equal(1, engine.Adapters[0].ConsecutiveFailures);
    }

    [Fact]
    public void AppConfig_Normalize_ClampsHookTimeoutMs()
    {
        var cfg = new AppConfig { HookTimeoutMs = 50 };
        var normalized = cfg.Normalize();
        Assert.Equal(1000, normalized.HookTimeoutMs);
    }
}
