# LinkManager State Machines & Correctness Audit

> **Status:** All confirmed issues (Issues 1–4), production hardening fixes, and default-route effective-metric tie fixes are complete and covered by 27 xUnit regression tests in `LinkManager.Tests`.

This document catalogs every **explicit** and **implicit** state machine in `LinkManager`, including states, invariants, transition tables, Mermaid diagrams, confirmed bugs found during the audit, fixes applied, and regression tests verifying each invariant.

---

## Inventory

| ID | Name | Kind | Primary Files |
|---|---|---|---|
| SM-1 | UI Display State | Explicit (`enum`) | `UI/IconRenderer.cs`, `UI/TrayIcon.cs` |
| SM-2 | Engine Lifecycle & RunLoop | Explicit (`EngineLifecycleState`) + Implicit sub-modes | `Engine/LinkEngine.cs`, `Engine/EngineRuntimeSeams.cs` |
| SM-3 | Per-Adapter Health & Hysteresis | Implicit | `Engine/HealthEvaluator.cs`, `Models/AdapterState.cs` |
| SM-4 | Group Switch Protocol | Implicit | `Engine/SwitchProtocol.cs`, `Engine/LinkEngine.cs` |
| SM-5 | Connectivity Probe Pipeline | Implicit | `Network/ConnectivityProbe.cs`, `Network/NativeIcmp.cs`, `Network/AdapterDnsResolver.cs` |
| SM-6 | Config Watcher & Tray Toggle State | Implicit | `Configuration/ConfigLoader.cs`, `UI/TrayIcon.cs`, `Helpers/AutoStartManager.cs` |

---

## SM-1: UI Display State (Explicit)

Defined by `IconRenderer.SystemState` and computed by pure helper `TrayIcon.ComputeSystemState(isPaused, isCoolingDown, activeGroupPriority, primaryGroupPriority)`.

### States
- `PrimaryActive` (Green) — highest-priority configured group (`PrimaryGroupPriority`) is active
- `BackupActive` (Amber) — fallback group (`ActiveGroupPriority > PrimaryGroupPriority`) is active
- `AllDead` (Red) — no healthy adapters (`ActiveGroupPriority < 0`)
- `Switching` (Blue) — `SwitchProtocol` / hold-down cooldown in progress
- `Paused` (Gray) — polling suspended by user

### Invariants
- **INV-1.1:** `ActiveGroupPriority == PrimaryGroupPriority` maps to `PrimaryActive` even when `PrimaryGroupPriority > 0`.
- **INV-1.2:** `IsCoolingDown` is always cleared in `finally` on completion, cancellation, or error.
- **INV-1.3:** Disposed `TrayIcon` unsubscribes all three engine event delegates and guards `SafeInvoke` / `UpdateDisplay` with `_disposed`.
- **INV-1.4:** Switch completion toast notifications are suppressed when `_engine.IsPaused` is `true`.

### Transition Table

| Priority Order | Guard (`TrayIcon.ComputeSystemState`) | Rendered State |
|---|---|---|
| 1 | `isPaused == true` | `Paused` |
| 2 | `isCoolingDown == true` | `Switching` |
| 3 | `activeGroupPriority < 0` | `AllDead` |
| 4 | `activeGroupPriority == primaryGroupPriority` | `PrimaryActive` |
| 5 | otherwise | `BackupActive` |

```mermaid
stateDiagram-v2
    [*] --> AllDead
    AllDead --> Switching: "Group switch starts"
    Switching --> PrimaryActive: "Active == Primary"
    Switching --> BackupActive: "Active > Primary"
    PrimaryActive --> Switching: "Switch to backup"
    BackupActive --> Switching: "Switch to primary or other backup"
    PrimaryActive --> AllDead: "All adapters unhealthy"
    BackupActive --> AllDead: "All adapters unhealthy"
    PrimaryActive --> Paused: "SetPaused(true)"
    BackupActive --> Paused: "SetPaused(true)"
    AllDead --> Paused: "SetPaused(true)"
    Switching --> Paused: "SetPaused(true)"
    Paused --> PrimaryActive: "Resume (primary active)"
    Paused --> BackupActive: "Resume (backup active)"
    Paused --> AllDead: "Resume (none active)"
```

---

## SM-2: Engine Lifecycle & RunLoop (Explicit + Implicit)

Lifecycle is explicitly represented by `internal enum EngineLifecycleState { Created, Running, Stopped, Disposed }` and serialized with `_lifecycleLock`. Events (`OnConfigReloaded`, `OnStateChanged`) are invoked outside `_lifecycleLock`.

### States
- `Created` — constructed, never started
- `Running` — single background `RunLoop` active with sub-modes:
  - `Bootstrapping` (`isFirstIteration == true`, per-call override `(1, 1)`)
  - `ForcedSinglePass` (`_forceReevaluateFlag` consumed atomically on loop thread, per-call override `(1, 1)`)
  - `Polling` (resolving, probing, evaluating)
  - `Waiting` (`_wakeSignal.WaitAsync(delayMs, ct)`)
  - `Switching/Cooldown` (`IsCoolingDown == true`)
  - `Paused` (`IsPaused == true`, waiting on `_wakeSignal.WaitAsync(PollIntervalMs, ct)`)
- `Stopped` — `Stop()` completed cleanly, `_cts` and `_loopTask` cleared/disposed
- `Disposed` — terminal state; all operations are safe no-ops

### Invariants
- **INV-2.1:** At most **one** `RunLoop` executes at any instant (serialized by `_lifecycleLock`).
- **INV-2.2:** `ReloadConfig()` when `Stopped` applies config and stays `Stopped`; `ReloadConfig()` when `Disposed` is a no-op.
- **INV-2.3:** `Stop()` and `ReloadConfig()` cancel probes (`WaitAsync(ct)`), hooks (`Kill(entireProcessTree: true)`), `netsh` (`Kill(entireProcessTree: true)`), and cooldown (`Task.Delay(..., ct)`) before returning.
- **INV-2.4:** `SetPaused(false)` wakes immediately via `_wakeSignal` and sets `_resetCountersFlag` so stale pre-pause counters are cleared on the loop thread before probing.
- **INV-2.5:** `ForceReevaluate()` is ignored while paused and never mutates `_adapters` from caller threads; when running, it executes exactly one immediate single-pass evaluation on the loop thread.
- **INV-2.6:** Single-instance guard (`Local\LinkManager_SingleInstance` mutex in `Program.cs`) prevents duplicate processes from fighting over `netsh` metrics or hooks.

### Transition Table

| From | Trigger / Guard | Actions | To |
|---|---|---|---|
| `Created` | `Start()` | Subscribe `INetworkChangeSource`, create `_cts`, start `RunLoop` | `Running` |
| `Running` | `Start()` | No-op | `Running` |
| `Running` | `Stop()` | Unsubscribe network source, cancel `_cts`, wait `_loopTask`, dispose `_cts` | `Stopped` |
| `Stopped` | `Start()` | Re-subscribe network source, create `_cts`, start `RunLoop` | `Running` |
| `Running` | `ReloadConfig(cfg)` | `StopUnlocked()`, `cfg.Normalize()`, rebuild, `StartUnlocked()`, emit events outside lock | `Running` |
| `Stopped` | `ReloadConfig(cfg)` | `cfg.Normalize()`, rebuild, emit events outside lock (stays stopped) | `Stopped` |
| `Disposed` | `Start()` / `Stop()` / `ReloadConfig()` / `Dispose()` | No-op | `Disposed` |
| `Any (!Disposed)` | `Dispose()` | Stop if running, mark `Disposed`, dispose `_wakeSignal` | `Disposed` |

```mermaid
stateDiagram-v2
    [*] --> Created
    Created --> Running: "Start()"
    Running --> Running: "ReloadConfig() [stop -> rebuild -> start]"
    Running --> Stopped: "Stop()"
    Stopped --> Stopped: "ReloadConfig() [rebuild only]"
    Stopped --> Running: "Start()"
    Created --> Disposed: "Dispose()"
    Running --> Disposed: "Dispose()"
    Stopped --> Disposed: "Dispose()"
```

---

## SM-3: Per-Adapter Health & Hysteresis (Implicit)

Tracked by `AdapterState` and updated by `HealthEvaluator.Evaluate(...)` with injected `TimeProvider` and per-call `failThresholdOverride` / `restoreThresholdOverride` / `minSuccessInterval`.

### States
Tuple `(IsPresent, IsHealthy, IsActive)`:
- `Absent` (`IsPresent = false, IsHealthy = false, IsActive = false`)
- `PresentUnhealthy` (`IsPresent = true, IsHealthy = false, IsActive = false`)
- `PresentHealthyInactive` (`IsPresent = true, IsHealthy = true, IsActive = false`)
- `PresentHealthyActive` (`IsPresent = true, IsHealthy = true, IsActive = true`)

### Invariants
- **INV-3.1:** `!IsPresent => !IsHealthy && !IsActive && ConsecutiveSuccesses == 0 && ConsecutiveFailures == 0 && LastSuccessCountedAtUtc == DateTimeOffset.MinValue`.
- **INV-3.2:** `IsActive => IsPresent && IsHealthy && Priority == ActiveGroupPriority` (both `RefreshGroupMetrics` and `SwitchProtocol` update **all** adapters, including unplugged ones with `InterfaceIndex < 0`).
- **INV-3.3:** Bootstrap and `ForceReevaluate` use per-call overrides `(1, 1)` and never mutate `HealthEvaluator.FailThreshold` / `RestoreThreshold`.
- **INV-3.4:** When online (`ActiveGroupPriority >= 0`) and not in single-pass mode, recovery successes must be spaced by `0.75 * PollIntervalMs`.
- **INV-3.5:** Presence/IP/name/failure-count changes emit `OnStateChanged` for UI refresh without firing unnecessary `SetMetricDual` calls.

### Transition Table

| From | Trigger / Guard | Actions | To |
|---|---|---|---|
| Any | `!IsPresent` | `IsHealthy = false`, `ResetCounters()` (`IsActive` cleared in Switch/Refresh) | `Absent` |
| `PresentUnhealthy` | `probeSuccess && count >= effectiveRestore` (respecting `minSuccessInterval`) | `IsHealthy = true`, `ConsecutiveFailures = 0` | `PresentHealthyInactive` |
| `PresentUnhealthy` | `!probeSuccess` | `ConsecutiveFailures++`, `ConsecutiveSuccesses = 0`, reset timestamp | `PresentUnhealthy` |
| `PresentHealthy*` | `!probeSuccess && ConsecutiveFailures >= effectiveFail` | `IsHealthy = false` | `PresentUnhealthy` |
| `PresentHealthy*` | `probeSuccess` | `ConsecutiveSuccesses++`, `ConsecutiveFailures = 0`, update timestamp | `PresentHealthy*` |

```mermaid
stateDiagram-v2
    [*] --> Absent
    Absent --> PresentUnhealthy: "Usable IPv4 assigned (non-APIPA)"
    PresentUnhealthy --> Absent: "Unplugged / APIPA / down"
    PresentUnhealthy --> PresentHealthyInactive: "Restore threshold met"
    PresentHealthyInactive --> PresentHealthyActive: "Group committed"
    PresentHealthyActive --> PresentHealthyInactive: "Higher priority group recovered"
    PresentHealthyInactive --> PresentUnhealthy: "Fail threshold met"
    PresentHealthyActive --> PresentUnhealthy: "Fail threshold met"
    PresentHealthyInactive --> Absent: "Unplugged"
    PresentHealthyActive --> Absent: "Unplugged"
```

---

## SM-4: Group Switch Protocol (Implicit)

Executed by `SwitchProtocol.Execute(..., ct, onCommitted)` when `bestGroup.Key != ActiveGroupPriority`.

### States
`Idle` -> `Announcing` -> `SettingMetrics` -> `CommittingFlagsAndGroup` -> `RunningHooks` -> `HoldingDown` -> `Completed` (or `Cancelled`).

### Invariants
- **INV-4.1:** `ActiveGroupPriority` is committed via `onCommitted` **only after** metrics finish and `IsActive` flags are updated (never prematurely before `SetMetricDual`).
- **INV-4.2:** `IsCoolingDown` is always cleared in `finally`.
- **INV-4.3:** Cancellation stops metric updates, running hook child processes, and cooldown promptly.
- **INV-4.4:** Each `ProcessHook` enforces `HookTimeoutMs` (default `30000ms`, clamped `>= 1000ms`), killing hung process trees on timeout without crashing or stalling failover; `MetricManager.RunNetsh` drains both stdout and stderr concurrently before waiting for exit.
- **INV-4.5:** Active adapters use `InterfaceMetric = 10` and best-effort `RouteMetric = 0` normalization (`store=active`) on their IPv4 default gateway; inactive/fallback adapters use `1000 + priority * 100` (clamped `[1000, 9999]`), preventing effective-metric ties (`RouteMetric + InterfaceMetric`).
- **INV-4.6:** Newly plugged-in or re-enumerated adapters (new `InterfaceIndex`) trigger `RefreshGroupMetrics` immediately even while the active group stays unchanged and before `RestoreThreshold` elapses.

### Transition Table

| Step | Action | Cancellation Support |
|---|---|---|
| Pre | `LinkEngine` sets `IsCoolingDown = true` and notifies UI (keeps prior `ActiveGroupPriority`) | `try/finally` clears `IsCoolingDown` |
| 1 | `OnSwitchStarted?.Invoke(targetGroup)` | — |
| 2 | `IMetricController.SetMetricDual(..., ct)` (`10` active / `1000+` fallback) + best-effort `NormalizeDefaultRouteMetric(..., ct)` on active adapters; `ct.ThrowIfCancellationRequested()` | Yes (`netsh` killed on cancel) |
| 3 | Set `adapter.IsActive = Priority == targetPriority && IsHealthy && IsPresent`; invoke `onCommitted?.Invoke(targetPriority)` | Atomic commit |
| 4 | `ct.ThrowIfCancellationRequested(); await hookRunner.RunAll(ct);` | Yes (`ProcessHook` killed on cancel) |
| 5 | `await Task.Delay(TimeSpan.FromMilliseconds(cooldownMs), _timeProvider, ct)` | Yes |
| 6 | `OnSwitchCompleted?.Invoke(targetGroup)` | — |

---

## SM-5: Connectivity Probe Pipeline (Implicit)

Executed by `ConnectivityProbe.CheckConnectivity(...)` (implements `IConnectivityProber`).

### States
- `Phase1_IcmpFastFail` — parallel `IcmpSendEcho2Ex` probes awaited with `Task.WhenAny(...).WaitAsync(ct)`; first `IP_SUCCESS (0)` cancels others and advances to Phase 2.
- `Phase2_HttpQuorum` — parallel adapter-bound HTTP GETs awaited with `Task.WhenAny(...).WaitAsync(ct)`; exits early when `passed >= _quorum` (`Healthy`) or `passed + remaining < _quorum` (`Dead`).
- `Cancelled` — propagates `OperationCanceledException` immediately even if native ICMP is still waiting on timeout.

### Invariants
- **INV-5.1:** ICMP success alone never declares an adapter healthy.
- **INV-5.2:** Both DNS UDP lookups and TCP HTTP sockets are pinned to the probed adapter (`IP_UNICAST_IF` + `Bind`).
- **INV-5.3:** Literal IPv4 returns immediately; literal IPv6 returns `null` immediately without sending malformed UDP A-record queries.
- **INV-5.4:** Caller cancellation exits `Task.WhenAny` loops immediately via `.WaitAsync(ct)`.
- **INV-5.5:** HTTP probes set `UseProxy = false` so system/localhost proxies cannot intercept or break adapter-bound sockets.

---

## SM-6: Config Watcher & Tray Toggle State (Implicit)

Managed by `ConfigLoader.Watch(...)` / `TryLoad(...)` and `TrayIcon`.

### States
- Watcher: `Idle`, `Watching`, `Debouncing`, `Loading`, `Stopped`.
- Auto-start toggle: `Idle`, `UpdatingTaskScheduler` (`_autoStartBusy = true`, menu item disabled), `Reverting`.

### Invariants
- **INV-6.1:** `TryLoad` uses `FileShare.ReadWrite | FileShare.Delete` with 3 retries on transient `IOException`; parse/IO errors never invoke `onReloaded` with empty defaults. Manual tray **Reload Config** also uses `TryLoad` and preserves the previous configuration on error.
- **INV-6.2:** `StopWatching()` atomically clears `_isWatching`, disposes `_debounceTimer`, and disposes `_watcher` under `_watchLock`.
- **INV-6.3:** `Changed`, `Created`, and matching `Renamed` events trigger debounced reloads (supporting atomic-save editors).
- **INV-6.4:** `_autoStartBusy` and disabling `_autoStartItem` serialize Task Scheduler updates and prevent concurrent `schtasks` races.

---

## Resolved Issues & Regression Tests

| Issue | Priority | Summary | Commit | Regression Tests (`LinkManager.Tests`) |
|---|---|---|---|---|
| **Issue 1** | P0 | Serialized `EngineLifecycleState` (`Start`/`Stop`/`ReloadConfig`/`Dispose`), prevented stopped/disposed resurrection, propagated `CancellationToken` through ICMP/HTTP/hooks/`netsh`/cooldown, hardened `ConfigLoader.TryLoad`/`Watch`, skipped unknown hook types, and added `AppConfig.Normalize()`. | `3a68cb1` | `LifecycleAndConfigTests.ConcurrentReloadConfig_NeverRunsOverlappingLoops`, `ReloadConfig_AfterStop_DoesNotResurrectEngine`, `ReloadConfig_AfterDispose_IsSafeNoOp`, `ReloadConfig_DuringLongCooldown_CancelsPromptlyAndRestarts`, `ConfigLoader_Watch_IgnoresMalformedJson_And_StopCancelsDebounce`, `ConfigLoader_TryLoad_RetriesOnTransientFileLock`, `HookRunner_SkipsUnknownTypes_And_AppConfigNormalizeClampsInvalidValues` |
| **Issue 2** | P1 | Updated `IsActive` for unplugged adapters in `RefreshGroupMetrics`, replaced mutable bootstrap threshold writes with per-call `failThresholdOverride`/`restoreThresholdOverride`, and committed `ActiveGroupPriority` via `onCommitted` after metrics & flags. | `7199218` | `StateInvariantTests.LoadBalancedGroup_UnpluggingOneMember_ClearsItsIsActiveFlag`, `HealthEvaluator_BootstrapOverrides_DoNotMutateConfiguredThresholds`, `SwitchProtocol_CancelledDuringMetricUpdate_DoesNotCommitActiveGroupPriority` |
| **Issue 3** | P1 | Made `ForceReevaluate()` single-pass and race-free on the loop thread, replaced raw `IsPaused` field writes with `SetPaused(bool)` (immediate wake + stale counter reset), and suppressed switch completion toasts while paused. | `109ecd7` | `PauseAndForceReevaluateTests.ForceReevaluate_RestoresUnhealthyAdapterInSinglePass`, `PauseAndResume_HaltsProbing_WakesImmediately_AndResetsStaleFailureCounters` |
| **Issue 4** | P2 | Added `PrimaryGroupPriority` and `TrayIcon.ComputeSystemState`, guarded `OnAutoStartToggled` with `_autoStartBusy`, unsubscribed engine events and guarded `_disposed` in `TrayIcon`, refreshed UI on presence/IP/name/failure-count changes without unnecessary metric writes, and rejected IPv6 literals in `AdapterDnsResolver`. | `895d4b0` | `UiProjectionAndEdgeCaseTests.ComputeSystemState_UsesConfiguredPrimaryPriority`, `PresenceFlipOnUnhealthyAdapter_FiresStateChanged_WithoutMetricWrites`, `AdapterDnsResolver_HandlesIpv4AndIpv6LiteralsWithoutNetwork`, `HealthEvaluator_EnforcesMinSuccessIntervalWithTimeProvider` |
| **Hardening** | P1 | Bypassed system proxies (`UseProxy = false`) in `ConnectivityProbe`, switched manual **Reload Config** to `TryLoad`, added per-hook `HookTimeoutMs` kill-on-timeout, added single-instance mutex in `Program.cs`, drained `netsh` stdout/stderr before wait, ignored `ForceReevaluate()` while paused, and guarded `cts.Dispose()` on uncompleted loop task. | `54f5614` | `ProductionHardeningTests.ProcessHook_TimesOutAndKillsHungProcess_WithoutThrowing`, `ForceReevaluate_WhilePaused_DoesNotArmSinglePassOverrideOnResume`, `AppConfig_Normalize_ClampsHookTimeoutMs` |
| **Route Metric Tie** | P0 | Raised fallback metric base from `100 + priority * 10` to `1000 + priority * 100` (clamped `[1000, 9999]`), added best-effort `NormalizeDefaultRouteMetricIpv4` (`metric=0 store=active`) for active adapters' default gateway, and triggered `RefreshGroupMetrics` immediately when an adapter is plugged in or changes `InterfaceIndex`. | *(current commit)* | `MetricRoutingTests.ComputeFallbackMetric_LeavesLargeHeadroomAboveCommonWindowsRouteMetrics`, `SwitchProtocol_SetsActiveMetricNormalizesRouteMetricAndSetsWideFallbackMetric`, `LinkEngine_NewlyPluggedInBackupAdapter_ImmediatelyReceivesFallbackMetricWhilePrimaryStaysActive` |
