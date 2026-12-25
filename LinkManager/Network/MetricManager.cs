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
    /// Computes the fallback metric for a given priority group.
    /// Active group (priority 0) gets 10. Priority 1 → 110, priority 2 → 120, etc.
    /// This gives Windows a native fallback order even between our polling cycles.
    /// </summary>
    public static int ComputeFallbackMetric(int priority)
        => 100 + (priority * 10);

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
