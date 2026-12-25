# LinkManager State Machines & Correctness Audit

> **Status:** Baseline audit (prior to Issue 1–4 fixes). Updated at the end of the fix series to reflect final invariants and regression test coverage.

This document catalogs every **explicit** and **implicit** state machine in `LinkManager`, including states, invariants, transition tables, Mermaid diagrams, and confirmed reachable bugs / invalid states discovered through code analysis (including concurrency and retry paths).

---

## Inventory

| ID | Name | Kind | Primary Files |
|---|---|---|---|
| SM-1 | UI Display State | Explicit (`enum`) | `UI/IconRenderer.cs`, `UI/TrayIcon.cs` |
| SM-2 | Engine Lifecycle & RunLoop | Implicit | `Engine/LinkEngine.cs` |
| SM-3 | Per-Adapter Health & Hysteresis | Implicit | `Engine/HealthEvaluator.cs`, `Models/AdapterState.cs` |
| SM-4 | Group Switch Protocol | Implicit | `Engine/SwitchProtocol.cs`, `Engine/LinkEngine.cs` |
| SM-5 | Connectivity Probe Pipeline | Implicit | `Network/ConnectivityProbe.cs`, `Network/NativeIcmp.cs`, `Network/AdapterDnsResolver.cs` |
| SM-6 | Config Watcher & Tray Toggle State | Implicit | `Configuration/ConfigLoader.cs`, `UI/TrayIcon.cs`, `Helpers/AutoStartManager.cs` |

---

## SM-1: UI Display State (Explicit)

Defined by `IconRenderer.SystemState` and computed in `TrayIcon.DetermineSystemState()`.

### States
- `PrimaryActive` (Green) — highest-priority configured group is active
- `BackupActive` (Amber) — fallback group is active
- `AllDead` (Red) — no healthy adapters (`ActiveGroupPriority < 0`)
- `Switching` (Blue) — `SwitchProtocol` / hold-down cooldown in progress
- `Paused` (Gray) — polling suspended by user

### Invariants (Intended)
- **INV-1.1:** If `ActiveGroupPriority` equals the lowest configured adapter priority, UI displays `PrimaryActive` (not `BackupActive`).
- **INV-1.2:** UI never shows `Switching` indefinitely after cancellation, reload, or error.
- **INV-1.3:** Disposed `TrayIcon` never receives engine callbacks or updates disposed WinForms controls.

### Transition Table (Baseline)

| Priority Order | Guard (`TrayIcon.DetermineSystemState`) | Rendered State |
|---|---|---|
| 1 | `_engine.IsPaused == true` | `Paused` |
| 2 | `_engine.IsCoolingDown == true` | `Switching` |
| 3 | `_engine.ActiveGroupPriority < 0` | `AllDead` |
| 4 | `_engine.ActiveGroupPriority == 0` | `PrimaryActive` |
| 5 | otherwise | `BackupActive` |

```mermaid
stateDiagram-v2
    [*] --> AllDead
    AllDead --> Switching: "Group switch starts"
    Switching --> PrimaryActive: "ActiveGroupPriority == 0"
    Switching --> BackupActive: "ActiveGroupPriority > 0"
    PrimaryActive --> Switching: "Switch to backup"
    BackupActive --> Switching: "Switch to primary or other backup"
    PrimaryActive --> AllDead: "All adapters unhealthy"
    BackupActive --> AllDead: "All adapters unhealthy"
    PrimaryActive --> Paused: "User pauses"
    BackupActive --> Paused: "User pauses"
    AllDead --> Paused: "User pauses"
    Switching --> Paused: "User pauses"
    Paused --> PrimaryActive: "Resume (P0 active)"
    Paused --> BackupActive: "Resume (backup active)"
    Paused --> AllDead: "Resume (none active)"
```

---

## SM-2: Engine Lifecycle & RunLoop (Implicit)

Managed by `LinkEngine` via `_cts`, `_loopTask`, `_networkEventsSubscribed`, `IsPaused`, `IsCoolingDown`, and `_forceReevaluate`.

### States
- `Created` — constructed, never started (`_cts == null`)
- `Running` — background `RunLoop` active with sub-modes:
  - `Bootstrapping` (`isFirstIteration == true`)
  - `Polling` (resolving, probing, evaluating)
  - `Waiting` (`_wakeSignal.WaitAsync(delayMs, ct)`)
  - `Switching/Cooldown` (`IsCoolingDown == true`)
  - `Paused` (`IsPaused == true`)
- `Reloading` — cancelling old loop, rebuilding subsystems, restarting
- `Stopped` — loop stopped (`Stop()` called)
- `Disposed` — resources torn down (`Dispose()` called)

### Invariants (Intended)
- **INV-2.1:** At most **one** `RunLoop` executes at any instant.
- **INV-2.2:** `ReloadConfig()` after `Stop()` does not restart the loop; `ReloadConfig()` after `Dispose()` is a no-op.
- **INV-2.3:** `Stop()` and `ReloadConfig()` cancel active probes, hooks, `netsh`, and cooldown promptly and wait for the previous loop to exit before starting a new one.
- **INV-2.4:** `IsPaused == true` halts probing and switch notifications; resuming wakes promptly and does not fire stale pre-pause failures.

### Transition Table (Baseline)

| From | Trigger / Guard | Actions | To |
|---|---|---|---|
| `Created` | `Start()` | Subscribe `NetworkChange`, create `_cts`, start `RunLoop` | `Running (Bootstrapping)` |
| `Running (Bootstrapping)` | Tick 1 completes | Temporarily mutate thresholds to `(1, 1)`, evaluate, restore | `Running (Waiting / Switching / AllDead)` |
| `Running (Waiting)` | Timeout, `NetworkChange`, or `ForceReevaluate()` | Run Steps 1–7 | `Running (Polling)` |
| `Running (Polling)` | `IsPaused == true` | `Task.Delay(PollIntervalMs, ct)` | `Running (Paused)` |
| `Running (Paused)` | `IsPaused == false` | Wait for remaining `Task.Delay` to expire | `Running (Polling)` |
| `Running` | `ReloadConfig(cfg)` | Cancel `_cts`, wait 3s, dispose `_cts`, rebuild, restart if `_cts != null` | `Running` (or overlap!) |
| `Running` | `Stop()` | Unsubscribe `NetworkChange`, cancel `_cts`, wait 5s | `Stopped` |
| `Stopped` | `ReloadConfig(cfg)` | `_cts` is still non-null -> calls `Start()`! (BUG) | `Running` |
| `Any` | `Dispose()` | Call `Stop()`, dispose `_cts` and `_wakeSignal` | `Disposed` |

```mermaid
stateDiagram-v2
    [*] --> Created
    Created --> Running: "Start()"
    Running --> Paused: "IsPaused = true"
    Paused --> Running: "IsPaused = false"
    Running --> Reloading: "ReloadConfig()"
    Reloading --> Running: "Rebuild & Start()"
    Running --> Stopped: "Stop()"
    Stopped --> Disposed: "Dispose()"
    Running --> Disposed: "Dispose()"
```

---

## SM-3: Per-Adapter Health & Hysteresis (Implicit)

Tracked by `AdapterState` and updated by `HealthEvaluator.Evaluate(...)`.

### States
Tuple `(IsPresent, IsHealthy, IsActive)`:
- `Absent` (`IsPresent = false, IsHealthy = false, IsActive = false`)
- `PresentUnhealthy` (`IsPresent = true, IsHealthy = false, IsActive = false`)
- `PresentHealthyInactive` (`IsPresent = true, IsHealthy = true, IsActive = false`)
- `PresentHealthyActive` (`IsPresent = true, IsHealthy = true, IsActive = true`)

### Invariants (Intended)
- **INV-3.1:** `!IsPresent => !IsHealthy && !IsActive && ConsecutiveSuccesses == 0 && ConsecutiveFailures == 0`.
- **INV-3.2:** `IsActive => IsPresent && IsHealthy && Priority == ActiveGroupPriority`.
- **INV-3.3:** `FailThreshold >= 1`, `RestoreThreshold >= 1`, `OfflineRestoreThreshold >= 1`, and bootstrap/force overrides never permanently mutate `HealthEvaluator.FailThreshold` or `RestoreThreshold`.
- **INV-3.4:** When online (`ActiveGroupPriority >= 0`), recovery successes must be spaced by `minSuccessInterval` (`0.75 * PollIntervalMs`) to prevent event-driven flapping.

### Transition Table (Baseline)

| From | Trigger / Guard | Actions | To |
|---|---|---|---|
| Any | `!IsPresent` | `IsHealthy = false`, `ResetCounters()` | `Absent` (note: `IsActive` cleared only in Switch/Refresh) |
| `PresentUnhealthy` | `probeSuccess && count >= effectiveRestore` (respecting `minSuccessInterval`) | `IsHealthy = true`, `ConsecutiveFailures = 0` | `PresentHealthyInactive` |
| `PresentUnhealthy` | `!probeSuccess` | `ConsecutiveFailures++`, `ConsecutiveSuccesses = 0`, reset timestamp | `PresentUnhealthy` |
| `PresentHealthy*` | `!probeSuccess && ConsecutiveFailures >= FailThreshold` | `IsHealthy = false` | `PresentUnhealthy` |
| `PresentHealthy*` | `probeSuccess` | `ConsecutiveSuccesses++`, `ConsecutiveFailures = 0`, update timestamp | `PresentHealthy*` |

```mermaid
stateDiagram-v2
    [*] --> Absent
    Absent --> PresentUnhealthy: "DHCP IPv4 assigned"
    PresentUnhealthy --> Absent: "Unplugged / APIPA / down"
    PresentUnhealthy --> PresentHealthyInactive: "Restore threshold met"
    PresentHealthyInactive --> PresentHealthyActive: "Group selected"
    PresentHealthyActive --> PresentHealthyInactive: "Higher priority group recovered"
    PresentHealthyInactive --> PresentUnhealthy: "Fail threshold met"
    PresentHealthyActive --> PresentUnhealthy: "Fail threshold met"
    PresentHealthyInactive --> Absent: "Unplugged"
    PresentHealthyActive --> Absent: "Unplugged"
```

---

## SM-4: Group Switch Protocol (Implicit)

Executed by `SwitchProtocol.Execute(...)` when `bestGroup.Key != ActiveGroupPriority`.

### States
`Idle` -> `Announcing` -> `SettingMetrics` -> `UpdatingActiveFlags` -> `RunningHooks` -> `HoldingDown` -> `Completed` (or `Cancelled`).

### Invariants (Intended)
- **INV-4.1:** `ActiveGroupPriority` matches the priority of all adapters with `IsActive == true` (or `-1` if none are active).
- **INV-4.2:** `IsCoolingDown` is always cleared on completion, cancellation, or exception.
- **INV-4.3:** Cancellation stops metric updates, running hook child processes, and cooldown immediately.

### Transition Table (Baseline)

| Step | Action | Cancellation Support |
|---|---|---|
| Pre | `LinkEngine` sets `ActiveGroupPriority = newPriority` and `IsCoolingDown = true` | None (premature commit) |
| 1 | `OnSwitchStarted?.Invoke(targetGroup)` | None |
| 2 | `MetricManager.SetMetricDual` for all `InterfaceIndex >= 0` in parallel | None (`netsh` ignores `ct`) |
| 3 | Set `adapter.IsActive = Priority == targetPriority && IsHealthy` | None |
| 4 | `ct.ThrowIfCancellationRequested(); await hookRunner.RunAll();` | Only before hooks start; running hook ignores `ct` |
| 5 | `await Task.Delay(cooldownMs, ct)` | Yes |
| 6 | `OnSwitchCompleted?.Invoke(targetGroup)` and `finally { IsCoolingDown = false; }` | Yes |

---

## SM-5: Connectivity Probe Pipeline (Implicit)

Executed by `ConnectivityProbe.CheckConnectivity(...)`.

### States
- `Phase1_IcmpFastFail` — parallel `IcmpSendEcho2Ex` probes; first `IP_SUCCESS (0)` cancels others and advances to Phase 2; all failures return `false`.
- `Phase2_HttpQuorum` — parallel adapter-bound HTTP GETs with content/status validation; exits early when `passed >= _quorum` (`Healthy`) or `passed + remaining < _quorum` (`Dead`).
- `Cancelled` — `ct` fired.

### Invariants (Intended)
- **INV-5.1:** ICMP success alone never declares an adapter healthy.
- **INV-5.2:** Both DNS UDP lookups and TCP HTTP sockets are pinned to the probed adapter (`IP_UNICAST_IF` + `Bind`).
- **INV-5.3:** Literal IPv6 hosts never cause malformed UDP A-record DNS queries.
- **INV-5.4:** Caller cancellation returns promptly even if a native `IcmpSendEcho2Ex` call is blocked waiting for timeout.

---

## SM-6: Config Watcher & Tray Toggle State (Implicit)

Managed by `ConfigLoader.Watch(...)` and `TrayIcon`.

### States
- Watcher: `Idle`, `Watching`, `Debouncing`, `Loading`, `Stopped`.
- Auto-start toggle: `Idle`, `UpdatingTaskScheduler`, `Reverting`.

### Invariants (Intended)
- **INV-6.1:** Transient file locks or malformed JSON during hot-reload must **never** wipe running adapter configuration with empty defaults.
- **INV-6.2:** `StopWatching()` atomically stops future callbacks and disposes any pending debounce timer.
- **INV-6.3:** Atomic-save editors (`Created` / `Renamed`) trigger hot-reload reliably.
- **INV-6.4:** Concurrent auto-start toggles cannot race `schtasks` Register/Unregister calls.

---

## Confirmed Reachable Bugs & Invalid States (Prioritized)

### Issue 1 (P0) — Engine Lifecycle Races, Non-Propagated Cancellation, and Destructive Hot-Reload
1. **1A — Unsynchronized lifecycle & resurrection (`LinkEngine.cs` lines 88–163):**
   - `Start()`, `Stop()`, `ReloadConfig()`, and `Dispose()` have no lock. Concurrent `ReloadConfig()` calls (e.g., manual menu click + `FileSystemWatcher`) can spawn overlapping `RunLoop` instances.
   - `ReloadConfig()` checks `bool wasRunning = _cts != null;`, which stays `true` after `Stop()` (because `Stop()` never sets `_cts = null` or disposes it) — so a delayed `ReloadConfig()` after `Stop()` or `Dispose()` resurrects a stopped/disposed engine.
   - If `_loopTask.Wait(3s)` times out during a hook/netsh/ICMP call, `ReloadConfig()` disposes `_cts` and starts a second loop while the first loop is still running.
2. **1B — `ConfigLoader` timer race, missed atomic saves, and config wipe (`ConfigLoader.cs` lines 44–113):**
   - `Load()` returns empty `new AppConfig()` (`Adapters = []`) on transient `IOException` (editor holding write lock) or parse error, so a hot-reload wipes all configured adapters into permanent `AllDead`.
   - `Watch()` only handles `Changed` (misses `Created`/`Renamed` atomic saves), has an unlocked `debounce` variable, and `StopWatching()` does not dispose the armed debounce timer or guard callbacks after stop.
3. **1C — Non-propagated cancellation & unvalidated config (`ProcessHook.cs`, `HookRunner.cs`, `MetricManager.cs`, `ConnectivityProbe.cs`, `AppConfig.cs`):**
   - `ProcessHook.ExecuteAsync`, `HookRunner.RunAll`, and `MetricManager` do not accept `CancellationToken` (blocking `Stop()`/`ReloadConfig()` on long-running hooks or `netsh`).
   - `ConnectivityProbe` `Task.WhenAny(...)` awaits cannot abort before a blocked native `IcmpSendEcho2Ex` call finishes.
   - `HookRunner` throws on unknown hook types (crashing startup/reload); negative adapter priorities collide with `ActiveGroupPriority = -1` sentinel; invalid intervals/thresholds/negative cooldowns are unclamped.

### Issue 2 (P1) — Adapter & Group State Invariants
1. **2A — Stuck `IsActive = true` on unplugged load-balanced member (`LinkEngine.cs` lines 311–326):**
   - `RefreshGroupMetrics` filters `.Where(a => a.InterfaceIndex >= 0)` *before* updating `adapter.IsActive`. When one adapter in a multi-adapter priority group is unplugged (`InterfaceIndex == -1`), its `IsActive` stays `true` forever, violating INV-3.2.
2. **2B — Bootstrap threshold corruption on exception (`LinkEngine.cs` lines 177–207):**
   - Bootstrap mutates `_healthEvaluator.UpdateThresholds(1, 1)` and restores only after evaluating all adapters. An exception in between permanently locks thresholds to `(1, 1)`.
3. **2C — Premature `ActiveGroupPriority` commit (`LinkEngine.cs` lines 238–256, `SwitchProtocol.cs`):**
   - `ActiveGroupPriority = newPriority` runs *before* `SwitchProtocol.Execute` applies metrics and updates `IsActive`. If cancelled or failed before commit, `ActiveGroupPriority` disagrees with `IsActive` flags, violating INV-4.1.

### Issue 3 (P1) — `ForceReevaluate` and `Pause`/`Resume` Transitions
1. **3A — Data race and inverted behavior in `ForceReevaluate()` (`LinkEngine.cs` lines 131–137, 267–273):**
   - `ForceReevaluate()` calls `a.ResetCounters()` from the UI thread while `RunLoop` reads/writes those fields.
   - It resets hysteresis counters to `0` *without* lowering thresholds, so clicking "Force Re-evaluate" actually delays recovery instead of forcing immediate evaluation, and triggers a redundant back-to-back double poll at the end of the tick.
2. **3B — `IsPaused` uninterruptible sleep, stale counters, and post-pause toasts (`LinkEngine.cs` lines 142–147, `TrayIcon.cs` lines 52–56):**
   - `if (IsPaused)` uses `Task.Delay(_config.PollIntervalMs, ct)` instead of `_wakeSignal.WaitAsync(...)`, so resuming can stall up to 5 seconds.
   - Resuming preserves stale pre-pause failure/success counters.
   - `TrayIcon` emits `"Now active"` switch completion toast even if the user paused during the switch.

### Issue 4 (P2) — UI State Projection, Disposal Safety, AutoStart Re-entrancy, Presence Refresh, and IPv6 Literal DNS Guard
1. **4A — Hardcoded `ActiveGroupPriority == 0` (`TrayIcon.cs` lines 166, 208):**
   - Configs whose lowest priority is `> 0` (e.g., `1` or `10`) are mislabeled `BackupActive` / `"Backup (Group X)"`.
2. **4B — Unguarded `async void OnAutoStartToggled` (`TrayIcon.cs` lines 241–267):**
   - Rapid clicks can invoke concurrent `schtasks` Register/Unregister calls out of order.
3. **4C — Event leak & post-dispose UI calls (`TrayIcon.cs` lines 49–56, 281–292):**
   - `TrayIcon.Dispose()` never unsubscribes from `LinkEngine` events, and `SafeInvoke` / `UpdateDisplay` do not guard against `_disposed`.
4. **4D — Stale presence tooltip & IPv6 literal DNS query (`LinkEngine.cs` lines 260–264, `AdapterDnsResolver.cs` lines 51–53):**
   - Presence flips (`IsPresent: false <-> true`) on already-unhealthy adapters do not trigger `OnStateChanged`, leaving tooltip stale (`"Unplugged"` vs `"No Internet"`).
   - `AdapterDnsResolver.ResolveIpv4Async` checks `TryParse && InterNetwork`, so IPv6 literals fall through and send malformed UDP DNS A queries.
