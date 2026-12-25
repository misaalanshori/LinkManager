using System.Text.Json;
using LinkManager.Configuration;
using LinkManager.Engine;
using LinkManager.Hooks;
using Xunit;

namespace LinkManager.Tests;

public sealed class LifecycleAndConfigTests
{
    private static AppConfig CreateBasicConfig(int pollMs = 250, int cooldownMs = 0) => new()
    {
        Adapters = new List<AdapterProfileConfig>
        {
            new() { Identifier = "eth0", Priority = 0 }
        },
        PollIntervalMs = pollMs,
        OfflinePollIntervalMs = pollMs,
        SwitchCooldownMs = cooldownMs,
        FailThreshold = 2,
        RestoreThreshold = 2,
        OfflineRestoreThreshold = 1
    };

    [Fact]
    public async Task ConcurrentReloadConfig_NeverRunsOverlappingLoops()
    {
        var runtime = new FakeAdapterRuntime();
        runtime.Set("eth0", "192.168.1.10", 1);

        var metrics = new FakeMetricController();
        int activeProbes = 0;
        int maxConcurrentProbes = 0;

        using var engine = new LinkEngine(
            CreateBasicConfig(pollMs: 250, cooldownMs: 0),
            runtime,
            _ => new FakeProber(async (_, _, ct) =>
            {
                int now = Interlocked.Increment(ref activeProbes);
                int prevMax;
                while (now > (prevMax = Volatile.Read(ref maxConcurrentProbes)))
                {
                    if (Interlocked.CompareExchange(ref maxConcurrentProbes, now, prevMax) == prevMax)
                        break;
                }

                try
                {
                    await Task.Delay(30, ct);
                    return true;
                }
                finally
                {
                    Interlocked.Decrement(ref activeProbes);
                }
            }),
            metrics,
            () => new FakeNetworkChangeSource());

        engine.Start();
        await Task.Delay(50);

        var reloadTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => engine.ReloadConfig(CreateBasicConfig(pollMs: 250, cooldownMs: 0))))
            .ToArray();

        await Task.WhenAll(reloadTasks);
        await Task.Delay(80);
        engine.Stop();

        Assert.Equal(1, maxConcurrentProbes);
        Assert.Equal(LinkEngine.EngineLifecycleState.Stopped, engine.LifecycleState);
    }

    [Fact]
    public void ReloadConfig_AfterStop_DoesNotResurrectEngine()
    {
        var runtime = new FakeAdapterRuntime();
        runtime.Set("eth0", "192.168.1.10", 1);

        var prober = new FakeProber((_, _, _) => Task.FromResult(true));
        using var engine = new LinkEngine(
            CreateBasicConfig(),
            runtime,
            _ => prober,
            new FakeMetricController(),
            () => new FakeNetworkChangeSource());

        engine.Start();
        engine.Stop();
        Assert.Equal(LinkEngine.EngineLifecycleState.Stopped, engine.LifecycleState);

        int callsAfterStop = prober.CallCount;
        engine.ReloadConfig(CreateBasicConfig());

        Assert.Equal(LinkEngine.EngineLifecycleState.Stopped, engine.LifecycleState);
        Assert.Equal(callsAfterStop, prober.CallCount);
    }

    [Fact]
    public void ReloadConfig_AfterDispose_IsSafeNoOp()
    {
        var engine = new LinkEngine(
            CreateBasicConfig(),
            new FakeAdapterRuntime(),
            _ => new FakeProber((_, _, _) => Task.FromResult(true)),
            new FakeMetricController(),
            () => new FakeNetworkChangeSource());

        engine.Start();
        engine.Dispose();
        Assert.Equal(LinkEngine.EngineLifecycleState.Disposed, engine.LifecycleState);

        int reloadedCount = 0;
        engine.OnConfigReloaded += _ => reloadedCount++;

        engine.ReloadConfig(CreateBasicConfig());

        Assert.Equal(LinkEngine.EngineLifecycleState.Disposed, engine.LifecycleState);
        Assert.Equal(0, reloadedCount);
    }

    [Fact]
    public async Task ReloadConfig_DuringLongCooldown_CancelsPromptlyAndRestarts()
    {
        var runtime = new FakeAdapterRuntime();
        runtime.Set("eth0", "192.168.1.10", 1);

        var enteredCooldown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var metrics = new FakeMetricController();

        using var engine = new LinkEngine(
            CreateBasicConfig(pollMs: 250, cooldownMs: 30000),
            runtime,
            _ => new FakeProber((_, _, _) => Task.FromResult(true)),
            metrics,
            () => new FakeNetworkChangeSource());

        engine.OnStateChanged += () =>
        {
            if (engine.IsCoolingDown)
                enteredCooldown.TrySetResult();
        };

        engine.Start();
        await enteredCooldown.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        engine.ReloadConfig(CreateBasicConfig(pollMs: 250, cooldownMs: 0));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"ReloadConfig took too long: {sw.Elapsed}");
        Assert.Equal(LinkEngine.EngineLifecycleState.Running, engine.LifecycleState);
        engine.Stop();
    }

    [Fact]
    public async Task ConfigLoader_Watch_IgnoresMalformedJson_And_StopCancelsDebounce()
    {
        var dir = Path.Combine(Path.GetTempPath(), "LinkManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");

        try
        {
            var initial = CreateBasicConfig();
            File.WriteAllText(path, JsonSerializer.Serialize(initial));

            var reloads = new List<AppConfig>();
            var validReloadTcs = new TaskCompletionSource<AppConfig>(TaskCreationOptions.RunContinuationsAsynchronously);

            ConfigLoader.Watch(path, cfg =>
            {
                reloads.Add(cfg);
                validReloadTcs.TrySetResult(cfg);
            }, debounceMs: 120);

            // Write malformed JSON — must NOT invoke callback
            File.WriteAllText(path, "{ broken json");
            await Task.Delay(350);
            Assert.Empty(reloads);

            // Write valid JSON — MUST invoke callback
            var updated = CreateBasicConfig(pollMs: 1234);
            File.WriteAllText(path, JsonSerializer.Serialize(updated));
            var received = await validReloadTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1234, received.PollIntervalMs);
            Assert.Single(received.Adapters);

            // Write again and immediately stop watching before debounce fires
            var countBeforeStop = reloads.Count;
            File.WriteAllText(path, JsonSerializer.Serialize(CreateBasicConfig(pollMs: 2222)));
            ConfigLoader.StopWatching();
            await Task.Delay(350);
            Assert.Equal(countBeforeStop, reloads.Count);
        }
        finally
        {
            ConfigLoader.StopWatching();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ConfigLoader_TryLoad_RetriesOnTransientFileLock()
    {
        var dir = Path.Combine(Path.GetTempPath(), "LinkManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");

        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(CreateBasicConfig(pollMs: 777)));

            using var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var releaseTask = Task.Run(async () =>
            {
                await Task.Delay(60);
                lockStream.Dispose();
            });

            bool ok = ConfigLoader.TryLoad(path, out var config);
            await releaseTask;

            Assert.True(ok);
            Assert.NotNull(config);
            Assert.Equal(777, config!.PollIntervalMs);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task HookRunner_SkipsUnknownTypes_And_AppConfigNormalizeClampsInvalidValues()
    {
        var logs = new List<string>();
        var runner = new HookRunner(new List<HookConfig>
        {
            new() { Type = "webhook", Path = "https://example.com" },
            new() { Type = "powershell", Path = "Get-Date" }
        }, logs.Add);

        Assert.Equal(0, runner.Count);
        await runner.RunAll();
        Assert.Contains(logs, l => l.Contains("Skipping unknown hook type"));

        var raw = new AppConfig
        {
            Adapters = new List<AdapterProfileConfig>
            {
                new() { Identifier = "   ", Priority = 0 },
                new() { Identifier = " eth0 ", Priority = -5 },
                new() { Identifier = "wifi", Priority = 2 }
            },
            PollIntervalMs = 0,
            OfflinePollIntervalMs = -100,
            SwitchCooldownMs = -50,
            FailThreshold = 0,
            RestoreThreshold = -1,
            OfflineRestoreThreshold = 0,
            ProbeTimeoutMs = 10
        };

        var normalized = raw.Normalize();
        Assert.Equal(2, normalized.Adapters.Count);
        Assert.Equal("eth0", normalized.Adapters[0].Identifier);
        Assert.Equal(0, normalized.Adapters[0].Priority);
        Assert.Equal(2, normalized.Adapters[1].Priority);
        Assert.True(normalized.PollIntervalMs >= 250);
        Assert.True(normalized.OfflinePollIntervalMs >= 250);
        Assert.Equal(0, normalized.SwitchCooldownMs);
        Assert.Equal(1, normalized.FailThreshold);
        Assert.Equal(1, normalized.RestoreThreshold);
        Assert.Equal(1, normalized.OfflineRestoreThreshold);
        Assert.True(normalized.ProbeTimeoutMs >= 100);
    }
}
