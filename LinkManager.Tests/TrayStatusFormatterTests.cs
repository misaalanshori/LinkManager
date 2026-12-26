using System.Net;
using LinkManager.Configuration;
using LinkManager.Engine;
using LinkManager.Models;
using LinkManager.UI;
using Xunit;

namespace LinkManager.Tests;

public sealed class TrayStatusFormatterTests
{
    private static LinkEngine CreateEngine(
        int failThreshold = 5,
        int restoreThreshold = 10,
        int offlineRestoreThreshold = 2,
        int pollMs = 5000,
        int offlinePollMs = 1500)
    {
        var cfg = new AppConfig
        {
            Adapters = new List<AdapterProfileConfig>
            {
                new() { Identifier = "vEthernet (VMSwitch)", Priority = 0 },
                new() { Identifier = "UsbNcm Host Device", Priority = 1 }
            },
            FailThreshold = failThreshold,
            RestoreThreshold = restoreThreshold,
            OfflineRestoreThreshold = offlineRestoreThreshold,
            PollIntervalMs = pollMs,
            OfflinePollIntervalMs = offlinePollMs
        };

        return new LinkEngine(
            cfg,
            new FakeAdapterRuntime(),
            _ => new FakeProber((_, _, _) => Task.FromResult(true)),
            new FakeMetricController(),
            () => new FakeNetworkChangeSource());
    }

    [Fact]
    public void EscapeMnemonic_DoublesAmpersands()
    {
        Assert.Equal("A && B && C", TrayStatusFormatter.EscapeMnemonic("A & B & C"));
    }

    [Fact]
    public void FormatAdapterMenuLabel_CoversAllHealthStates()
    {
        using var engine = CreateEngine();

        var active = new AdapterState
        {
            Identifier = "vEthernet (VMSwitch)",
            InterfaceName = "vEthernet (VMSwitch)",
            Priority = 0,
            IsPresent = true,
            IsHealthy = true,
            IsActive = true,
            CurrentIp = "192.168.0.7",
            LastProbeDurationMs = 113
        };
        Assert.Equal("● [P0] vEthernet (VMSwitch) — Active (192.168.0.7, 113ms)",
            TrayStatusFormatter.FormatAdapterMenuLabel(active, engine));

        var degrading = new AdapterState
        {
            Identifier = "vEthernet (VMSwitch)",
            InterfaceName = "vEthernet (VMSwitch)",
            Priority = 0,
            IsPresent = true,
            IsHealthy = true,
            IsActive = true,
            ConsecutiveFailures = 2,
            CurrentIp = "192.168.0.7",
            LastProbeDurationMs = 2500
        };
        Assert.Contains("Active — Degrading (2/5 fails)",
            TrayStatusFormatter.FormatAdapterMenuLabel(degrading, engine));

        var standby = new AdapterState
        {
            Identifier = "UsbNcm Host Device",
            InterfaceName = "Ethernet 27",
            Priority = 1,
            IsPresent = true,
            IsHealthy = true,
            IsActive = false,
            CurrentIp = "192.168.120.134",
            LastProbeDurationMs = 140
        };
        Assert.Equal("○ [P1] Ethernet 27 — Healthy (Standby) (192.168.120.134, 140ms)",
            TrayStatusFormatter.FormatAdapterMenuLabel(standby, engine));

        var recoveringOffline = new AdapterState
        {
            Identifier = "UsbNcm Host Device",
            InterfaceName = "Ethernet 27",
            Priority = 1,
            IsPresent = true,
            IsHealthy = false,
            ConsecutiveSuccesses = 1,
            CurrentIp = "192.168.120.134"
        };
        // Engine starts with ActiveGroupPriority == -1 (offline), so restore target is OfflineRestoreThreshold (2)
        Assert.Contains("Recovering (1/2)",
            TrayStatusFormatter.FormatAdapterMenuLabel(recoveringOffline, engine));

        var unplugged = new AdapterState
        {
            Identifier = "Remote NDIS Compatible Device",
            Priority = 1,
            IsPresent = false
        };
        Assert.Equal("✕ [P1] Remote NDIS Compatible Device — Unplugged",
            TrayStatusFormatter.FormatAdapterMenuLabel(unplugged, engine));
    }

    [Fact]
    public void FormatAdapterDetailLines_IncludesFullMetadata()
    {
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 10, TimeSpan.Zero);
        using var engine = CreateEngine();

        var adapter = new AdapterState
        {
            Identifier = "UsbNcm Host Device",
            InterfaceName = "Ethernet 27",
            InterfaceIndex = 91,
            Priority = 1,
            IsPresent = true,
            IsHealthy = true,
            IsActive = false,
            CurrentIp = "192.168.120.134",
            DefaultGateway = "192.168.120.1",
            DnsServers = new[] { IPAddress.Parse("192.168.120.1"), IPAddress.Parse("1.1.1.1") },
            AppliedMetric = 1100,
            LastProbeDurationMs = 95,
            LastProbeSucceeded = true,
            LastProbeAtUtc = now.AddSeconds(-4),
            ConsecutiveSuccesses = 3,
            ConsecutiveFailures = 0
        };

        var lines = TrayStatusFormatter.FormatAdapterDetailLines(adapter, engine, now);

        Assert.Contains("Config ID: UsbNcm Host Device", lines);
        Assert.Contains("Interface: Ethernet 27 (ifIndex 91)", lines);
        Assert.Contains("Priority: 1 (Backup)", lines);
        Assert.Contains("IPv4: 192.168.120.134", lines);
        Assert.Contains("Gateway: 192.168.120.1", lines);
        Assert.Contains("DNS: 192.168.120.1, 1.1.1.1", lines);
        Assert.Contains("Applied Metric: 1100", lines);
        Assert.Contains("Last Probe: OK in 95ms (4s ago)", lines);
        Assert.Contains(lines, l => l.StartsWith("Hysteresis: 3 OK / 0 fails"));
    }

    [Fact]
    public void GetRecentLogs_IsCappedAt20Entries_AndIncludedInDiagnosticsReport()
    {
        using var engine = CreateEngine();

        for (int i = 0; i < 25; i++)
            engine.ForceReevaluate();

        var logs = engine.GetRecentLogs();
        Assert.Equal(20, logs.Count);
        Assert.All(logs, line => Assert.Contains("Force re-evaluate requested.", line));

        var report = TrayStatusFormatter.FormatDiagnosticsReport(engine, DateTimeOffset.UtcNow);
        Assert.Contains("LinkManager Diagnostics", report);
        Assert.Contains("Adapters:", report);
        Assert.Contains("Recent Events:", report);
        Assert.Contains("Force re-evaluate requested.", report);
    }
}
