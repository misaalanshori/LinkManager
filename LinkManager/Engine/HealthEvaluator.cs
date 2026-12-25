using LinkManager.Models;

namespace LinkManager.Engine;

/// <summary>
/// Applies hysteresis to adapter health state.
/// An adapter must fail <see cref="FailThreshold"/> consecutive probes to be marked unhealthy,
/// and must pass <see cref="RestoreThreshold"/> consecutive probes to be marked healthy again.
/// This prevents route flapping from intermittent connectivity.
/// </summary>
public sealed class HealthEvaluator
{
    private readonly TimeProvider _timeProvider;

    public int FailThreshold { get; private set; }
    public int RestoreThreshold { get; private set; }

    public HealthEvaluator(int failThreshold, int restoreThreshold, TimeProvider? timeProvider = null)
    {
        FailThreshold = failThreshold;
        RestoreThreshold = restoreThreshold;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Updates the adapter's health tracking based on the latest probe result.
    /// </summary>
    /// <returns>True if <see cref="AdapterState.IsHealthy"/> changed this call.</returns>
    public bool Evaluate(
        AdapterState adapter,
        bool probeSuccess,
        int? restoreThresholdOverride = null,
        TimeSpan? minSuccessInterval = null,
        int? failThresholdOverride = null)
    {
        // Adapter is physically absent — force unhealthy immediately, no hysteresis
        if (!adapter.IsPresent)
        {
            var wasHealthy = adapter.IsHealthy;
            adapter.IsHealthy = false;
            adapter.ResetCounters();
            return wasHealthy; // changed if it was healthy before
        }

        if (probeSuccess)
        {
            adapter.ConsecutiveFailures = 0;
            var now = _timeProvider.GetUtcNow();

            if (!adapter.IsHealthy)
            {
                bool canCount = adapter.ConsecutiveSuccesses == 0
                    || minSuccessInterval == null
                    || (now - adapter.LastSuccessCountedAtUtc) >= minSuccessInterval.Value;

                if (canCount)
                {
                    adapter.ConsecutiveSuccesses++;
                    adapter.LastSuccessCountedAtUtc = now;
                }

                int effectiveThreshold = Math.Max(1, restoreThresholdOverride ?? RestoreThreshold);
                if (adapter.ConsecutiveSuccesses >= effectiveThreshold)
                {
                    adapter.IsHealthy = true;
                    return true; // CHANGED: unhealthy → healthy
                }
            }
            else
            {
                adapter.ConsecutiveSuccesses++;
                adapter.LastSuccessCountedAtUtc = now;
            }
        }
        else
        {
            adapter.ConsecutiveFailures++;
            adapter.ConsecutiveSuccesses = 0;
            adapter.LastSuccessCountedAtUtc = DateTimeOffset.MinValue;

            int effectiveFailThreshold = Math.Max(1, failThresholdOverride ?? FailThreshold);
            if (adapter.IsHealthy && adapter.ConsecutiveFailures >= effectiveFailThreshold)
            {
                adapter.IsHealthy = false;
                return true; // CHANGED: healthy → unhealthy
            }
        }

        return false; // no change
    }

    /// <summary>
    /// Updates thresholds — called when config is reloaded.
    /// </summary>
    public void UpdateThresholds(int failThreshold, int restoreThreshold)
    {
        FailThreshold = failThreshold;
        RestoreThreshold = restoreThreshold;
    }
}
