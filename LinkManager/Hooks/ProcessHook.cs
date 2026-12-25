using System.Diagnostics;

namespace LinkManager.Hooks;

/// <summary>
/// A hook that spawns an external process (e.g., powershell.exe, a .bat script).
/// Captures stdout/stderr and logs exit code.
/// </summary>
public sealed class ProcessHook : IHook
{
    private readonly string _path;
    private readonly string _args;
    private readonly Action<string> _log;
    private readonly int _timeoutMs;

    public string Name => $"Process: {_path} {_args}".TrimEnd();

    public ProcessHook(string path, string args, Action<string>? log = null, int timeoutMs = 30000)
    {
        _path = path;
        _args = args;
        _log = log ?? Console.WriteLine;
        _timeoutMs = Math.Max(100, timeoutMs);
    }

    public async Task ExecuteAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _log($"[Hook] Running: {Name}");
        Process? proc = null;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeoutMs);

            var psi = new ProcessStartInfo(_path, _args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start process: {_path}");

            var stdout = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderr = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            await proc.WaitForExitAsync(timeoutCts.Token);
            await Task.WhenAll(stdout, stderr);

            _log($"[Hook] Exit {proc.ExitCode}: {_path}");
            if (!string.IsNullOrWhiteSpace(stderr.Result))
                _log($"[Hook] STDERR: {stderr.Result.Trim()}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            KillProcessTree(proc);
            _log($"[Hook] TIMEOUT ({_timeoutMs}ms): {Name}");
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(proc);
            throw;
        }
        catch (Exception ex)
        {
            _log($"[Hook] ERROR running {Name}: {ex.Message}");
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static void KillProcessTree(Process? proc)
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
    }
}
