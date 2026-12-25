using LinkManager.Configuration;

namespace LinkManager.Hooks;

/// <summary>
/// Builds and runs the list of configured hooks after each group switch.
/// Each hook is run sequentially; failures are caught and logged — never fatal.
/// </summary>
public sealed class HookRunner
{
    private readonly List<IHook> _hooks;
    private readonly Action<string> _log;

    public HookRunner(List<HookConfig> configs, Action<string>? log = null, int hookTimeoutMs = 30000)
    {
        _log = log ?? Console.WriteLine;
        _hooks = new List<IHook>();

        foreach (var c in configs)
        {
            switch (c.Type?.ToLowerInvariant())
            {
                case "process":
                    _hooks.Add(new ProcessHook(c.Path, c.Args, _log, hookTimeoutMs));
                    break;
                default:
                    _log($"[Hooks] Skipping unknown hook type: '{c.Type}'");
                    break;
            }
        }
    }

    /// <summary>
    /// Runs all hooks in order. Each hook failure is logged and skipped.
    /// Cancellation stops remaining hooks and propagates OperationCanceledException.
    /// </summary>
    public async Task RunAll(CancellationToken ct = default)
    {
        if (_hooks.Count == 0) return;

        _log($"[Hooks] Running {_hooks.Count} hook(s)...");
        foreach (var hook in _hooks)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await hook.ExecuteAsync(ct);
            }
            catch (OperationCanceledException)
            {
                _log($"[Hooks] Cancelled during hook '{hook.Name}'.");
                throw;
            }
            catch (Exception ex)
            {
                _log($"[Hooks] Hook '{hook.Name}' threw: {ex.Message}");
            }
        }
        _log("[Hooks] All hooks completed.");
    }

    /// <summary>Number of registered hooks.</summary>
    public int Count => _hooks.Count;
}
