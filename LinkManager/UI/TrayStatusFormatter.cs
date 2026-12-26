using System.Text;
using LinkManager.Engine;
using LinkManager.Models;

namespace LinkManager.UI;

/// <summary>
/// Pure, UI-independent formatting helpers for the system tray menu,
/// adapter detail submenus, recent events, and diagnostics clipboard export.
/// </summary>
internal static class TrayStatusFormatter
{
    internal static string EscapeMnemonic(string text)
        => text.Replace("&", "&&", StringComparison.Ordinal);

    internal static string FormatRelativeAge(DateTimeOffset? utcTimestamp, DateTimeOffset nowUtc)
    {
        if (utcTimestamp == null) return "never";

        var elapsed = nowUtc - utcTimestamp.Value;
        if (elapsed < TimeSpan.FromSeconds(1)) return "just now";
        if (elapsed < TimeSpan.FromMinutes(1)) return $"{(int)elapsed.TotalSeconds}s ago";
        if (elapsed < TimeSpan.FromHours(1)) return $"{(int)elapsed.TotalMinutes}m ago";
        if (elapsed < TimeSpan.FromDays(1)) return $"{(int)elapsed.TotalHours}h ago";
        return $"{(int)elapsed.TotalDays}d ago";
    }

    internal static string FormatInterval(int ms)
        => ms % 1000 == 0 ? $"{ms / 1000}s" : $"{ms / 1000.0:0.#}s";

    internal static string FormatStatusSummary(LinkEngine engine)
    {
        if (engine.IsPaused)
            return "Status: ❚❚ Paused";
        if (engine.IsCoolingDown)
            return "Status: ⟳ Switching...";
        if (engine.ActiveGroupPriority < 0)
            return "Status: ✕ No Internet";
        if (engine.ActiveGroupPriority == engine.PrimaryGroupPriority)
            return $"Status: ✓ Stable — Primary (Group {engine.ActiveGroupPriority})";
        return $"Status: ⚠ Backup (Group {engine.ActiveGroupPriority})";
    }

    internal static string FormatMetaSummary(LinkEngine engine, DateTimeOffset nowUtc)
    {
        string pollText;
        if (engine.IsPaused)
        {
            pollText = "Poll: paused";
        }
        else if (engine.ActiveGroupPriority < 0)
        {
            int offlineMs = Math.Clamp(engine.OfflinePollIntervalMs, 500, Math.Max(500, engine.PollIntervalMs));
            pollText = $"Poll: {FormatInterval(offlineMs)} offline (last {FormatRelativeAge(engine.LastPollAtUtc, nowUtc)})";
        }
        else
        {
            pollText = $"Poll: {FormatInterval(engine.PollIntervalMs)} (last {FormatRelativeAge(engine.LastPollAtUtc, nowUtc)})";
        }

        string switchText = $"Last switch: {FormatRelativeAge(engine.LastSwitchAtUtc, nowUtc)}";
        return $"{pollText} • {switchText}";
    }

    internal static int GetEffectiveRestoreThreshold(LinkEngine engine)
        => engine.ActiveGroupPriority < 0
            ? Math.Clamp(engine.OfflineRestoreThreshold, 1, Math.Max(1, engine.RestoreThreshold))
            : Math.Max(1, engine.RestoreThreshold);

    internal static string FormatAdapterStateText(AdapterState adapter, LinkEngine engine, out string glyph)
    {
        if (!adapter.IsPresent)
        {
            glyph = "✕";
            return "Unplugged";
        }

        if (adapter.IsActive)
        {
            if (adapter.ConsecutiveFailures > 0)
            {
                glyph = "⚠";
                return $"Active — Degrading ({adapter.ConsecutiveFailures}/{engine.FailThreshold} fails)";
            }
            glyph = "●";
            return "Active";
        }

        if (adapter.IsHealthy)
        {
            if (adapter.ConsecutiveFailures > 0)
            {
                glyph = "⚠";
                return $"Standby — Degrading ({adapter.ConsecutiveFailures}/{engine.FailThreshold} fails)";
            }
            glyph = "○";
            return "Healthy (Standby)";
        }

        int restoreTarget = GetEffectiveRestoreThreshold(engine);
        if (adapter.ConsecutiveSuccesses > 0)
        {
            glyph = "⟳";
            return $"Recovering ({adapter.ConsecutiveSuccesses}/{restoreTarget})";
        }

        glyph = "✕";
        return adapter.ConsecutiveFailures > 0
            ? $"No Internet ({adapter.ConsecutiveFailures} fails)"
            : "No Internet";
    }

    internal static string FormatAdapterMenuLabel(AdapterState adapter, LinkEngine engine)
    {
        string stateText = FormatAdapterStateText(adapter, engine, out string glyph);
        string name = adapter.InterfaceName ?? adapter.Identifier;

        string extra = string.Empty;
        if (adapter.IsPresent)
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(adapter.CurrentIp))
                parts.Add(adapter.CurrentIp);
            if (adapter.LastProbeDurationMs.HasValue)
                parts.Add($"{adapter.LastProbeDurationMs.Value}ms");
            if (parts.Count > 0)
                extra = $" ({string.Join(", ", parts)})";
        }

        return $"{glyph} [P{adapter.Priority}] {name} — {stateText}{extra}";
    }

    internal static IReadOnlyList<string> FormatAdapterDetailLines(
        AdapterState adapter,
        LinkEngine engine,
        DateTimeOffset nowUtc)
    {
        string stateText = FormatAdapterStateText(adapter, engine, out _);
        string role = adapter.Priority == engine.PrimaryGroupPriority ? "Primary" : "Backup";
        string ifaceText = adapter.InterfaceIndex >= 0
            ? $"{adapter.InterfaceName ?? adapter.Identifier} (ifIndex {adapter.InterfaceIndex})"
            : "Not detected";
        string dnsText = adapter.DnsServers.Count > 0
            ? string.Join(", ", adapter.DnsServers.Select(d => d.ToString()))
            : "none";
        string metricText = adapter.AppliedMetric.HasValue
            ? adapter.AppliedMetric.Value.ToString()
            : "automatic";
        string lastProbeText = adapter.LastProbeAtUtc.HasValue && adapter.LastProbeDurationMs.HasValue
            ? $"{(adapter.LastProbeSucceeded == true ? "OK" : "Failed")} in {adapter.LastProbeDurationMs.Value}ms ({FormatRelativeAge(adapter.LastProbeAtUtc, nowUtc)})"
            : "none";

        int restoreTarget = GetEffectiveRestoreThreshold(engine);

        return new[]
        {
            $"Config ID: {adapter.Identifier}",
            $"Interface: {ifaceText}",
            $"Priority: {adapter.Priority} ({role})",
            $"State: {stateText}",
            $"IPv4: {adapter.CurrentIp ?? "none"}",
            $"Gateway: {adapter.DefaultGateway ?? "none"}",
            $"DNS: {dnsText}",
            $"Applied Metric: {metricText}",
            $"Last Probe: {lastProbeText}",
            $"Hysteresis: {adapter.ConsecutiveSuccesses} OK / {adapter.ConsecutiveFailures} fails (fail @ {engine.FailThreshold}, restore @ {restoreTarget})"
        };
    }

    internal static string FormatDiagnosticsReport(LinkEngine engine, DateTimeOffset nowUtc)
    {
        var sb = new StringBuilder();
        sb.AppendLine("LinkManager Diagnostics");
        sb.AppendLine(new string('=', 32));
        sb.AppendLine(FormatStatusSummary(engine));
        sb.AppendLine(FormatMetaSummary(engine, nowUtc));
        sb.AppendLine();
        sb.AppendLine("Adapters:");

        foreach (var adapter in engine.Adapters.OrderBy(a => a.Priority))
        {
            sb.AppendLine($"  {FormatAdapterMenuLabel(adapter, engine)}");
            foreach (var line in FormatAdapterDetailLines(adapter, engine, nowUtc))
                sb.AppendLine($"    - {line}");
        }

        sb.AppendLine();
        sb.AppendLine("Recent Events:");
        var logs = engine.GetRecentLogs();
        if (logs.Count == 0)
        {
            sb.AppendLine("  (No events yet)");
        }
        else
        {
            for (int i = logs.Count - 1; i >= 0; i--)
                sb.AppendLine($"  {logs[i]}");
        }

        return sb.ToString();
    }
}
