using System.Diagnostics;

namespace LinkManager.Network;

/// <summary>
/// Manages Windows interface metrics via netsh.
/// Requires the process to be running as Administrator.
/// </summary>
public static class MetricManager
{
    /// <summary>
    /// Sets the IPv4 metric for the given interface index.
    /// Lower metric = higher routing priority.
    /// </summary>
    public static async Task SetMetricIpv4(int interfaceIndex, int metric, CancellationToken ct = default)
        => await RunNetsh($"interface ipv4 set interface {interfaceIndex} metric={metric}", ct);

    /// <summary>
    /// Sets the IPv6 metric for the given interface index.
    /// </summary>
    public static async Task SetMetricIpv6(int interfaceIndex, int metric, CancellationToken ct = default)
        => await RunNetsh($"interface ipv6 set interface {interfaceIndex} metric={metric}", ct);

    /// <summary>
    /// Sets both IPv4 and IPv6 metrics for the given interface index.
    /// </summary>
    public static async Task SetMetricDual(int interfaceIndex, int metric, CancellationToken ct = default)
    {
        await SetMetricIpv4(interfaceIndex, metric, ct);
        await SetMetricIpv6(interfaceIndex, metric, ct);
    }

    /// <summary>
    /// Resets both IPv4 and IPv6 interface metrics back to Windows automatic (OSPF-calculated).
    /// Called when all adapters are dead so the system isn't left in a broken state.
    /// </summary>
    public static async Task ResetToAutomatic(int interfaceIndex, CancellationToken ct = default)
    {
        Exception? firstError = null;

        try
        {
            await RunNetsh($"interface ipv4 set interface {interfaceIndex} metric=automatic", ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            firstError ??= ex;
        }

        try
        {
            await RunNetsh($"interface ipv6 set interface {interfaceIndex} metric=automatic", ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            firstError ??= ex;
        }

        if (firstError != null)
            throw firstError;
    }

    /// <summary>
    /// Interface metric assigned to active (selected) adapters.
    /// </summary>
    public const int ActiveMetric = 10;

    /// <summary>
    /// Normalizes the active IPv4 default route's RouteMetric to 0 (active store only) so a
    /// stale/non-zero RouteMetric (e.g., Hyper-V VMSwitch RouteMetric=100) cannot tie or lose
    /// effective metric (RouteMetric + InterfaceMetric) against a fallback adapter.
    /// </summary>
    public static async Task NormalizeDefaultRouteMetricIpv4(
        int interfaceIndex,
        string gateway,
        CancellationToken ct = default)
        => await RunNetsh(
            $"interface ipv4 set route prefix=0.0.0.0/0 interface={interfaceIndex} nexthop={gateway} metric=0 store=active",
            ct);

    /// <summary>
    /// Computes the fallback metric for a given priority group.
    /// Active group gets 10. Fallbacks start at 1000 (P0 → 1000, P1 → 1100, P2 → 1200, ...)
    /// so non-zero Windows RouteMetrics (e.g., 100, 256, 512) can never tie or invert routing order.
    /// </summary>
    public static int ComputeFallbackMetric(int priority)
        => Math.Clamp(1000 + (Math.Max(0, priority) * 100), 1000, 9999);

    // ── Private ───────────────────────────────────────────────────────────────

    private static async Task RunNetsh(string arguments, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start netsh");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            await proc.WaitForExitAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask);

            if (proc.ExitCode != 0)
            {
                var err = stderrTask.Result;
                throw new InvalidOperationException(
                    $"netsh failed (exit {proc.ExitCode}): {err.Trim()}");
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (proc != null && !proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort cleanup
            }
            throw;
        }
        catch (Exception ex)
        {
            // Surface as console error — caller logs it
            Console.Error.WriteLine($"[MetricManager] netsh error: {ex.Message}");
            throw;
        }
        finally
        {
            proc?.Dispose();
        }
    }
}
