using LinkManager.Configuration;
using LinkManager.Engine;
using LinkManager.Helpers;
using LinkManager.Models;

namespace LinkManager.UI;

/// <summary>
/// Manages the system tray NotifyIcon, dynamic tooltip, icon color,
/// and context menu. Observes the LinkEngine via events.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly LinkEngine _engine;
    private readonly ToastNotifier _toastNotifier;
    private readonly ContextMenuStrip _menu;
    private readonly SynchronizationContext _syncContext;
    private AppConfig _config;
    private bool _suppressMenuEvents;
    private bool _autoStartBusy;
    private bool _disposed;

    // Stored event delegates so Dispose() cleanly unsubscribes
    private readonly Action _onStateChanged;
    private readonly Action<AppConfig> _onConfigReloaded;
    private readonly Action<IReadOnlyList<AdapterState>> _onSwitchCompleted;

    // Menu item references for toggling
    private ToolStripMenuItem _pauseItem = null!;
    private ToolStripMenuItem _notificationsItem = null!;
    private ToolStripMenuItem _autoStartItem = null!;
    private ToolStripMenuItem _statusItem = null!;

    // Tracks which icons we've created so we can dispose them
    private Icon? _currentIcon;

    public TrayIcon(LinkEngine engine, AppConfig config)
    {
        _engine = engine;
        _config = config;

        // Tray-only apps don't create a Form, so WinForms never auto-installs
        // WindowsFormsSynchronizationContext. We install it explicitly here on
        // the main thread so we can marshal engine events to the UI thread.
        if (SynchronizationContext.Current == null)
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        _syncContext = SynchronizationContext.Current!;

        _notifyIcon = new NotifyIcon { Visible = true, Text = "LinkManager" };
        _menu = BuildContextMenu();
        _notifyIcon.ContextMenuStrip = _menu;

        _toastNotifier = new ToastNotifier(_notifyIcon, () => _config.EnableNotifications);

        // Wire engine events (must marshal to UI thread via SynchronizationContext)
        _onStateChanged = () => SafeInvoke(UpdateDisplay);
        _onConfigReloaded = cfg => SafeInvoke(() => UpdateConfig(cfg));
        _onSwitchCompleted = group => SafeInvoke(() =>
        {
            if (_engine.IsPaused) return;
            var names = string.Join(", ", group.Select(a => a.Identifier));
            _toastNotifier.Notify("LinkManager — Network Switch", $"Now active: {names}");
        });

        engine.OnStateChanged += _onStateChanged;
        engine.OnConfigReloaded += _onConfigReloaded;
        engine.OnSwitchCompleted += _onSwitchCompleted;

        // Initial display
        UpdateDisplay();
    }

    // ── Context menu builder ──────────────────────────────────────────────────

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip();

        // Status label (disabled, updated dynamically)
        _statusItem = new ToolStripMenuItem("Status: Initializing...")
        {
            Enabled = false,
            Font = new Font(SystemFonts.MenuFont!, FontStyle.Bold)
        };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());

        // Force Re-evaluate
        var forceItem = new ToolStripMenuItem("Force Re-evaluate");
        forceItem.Click += (_, _) => _engine.ForceReevaluate();
        menu.Items.Add(forceItem);

        // Pause / Resume
        _pauseItem = new ToolStripMenuItem("Pause Auto-Fallback");
        _pauseItem.Click += OnPauseClicked;
        menu.Items.Add(_pauseItem);

        menu.Items.Add(new ToolStripSeparator());

        // Notifications toggle
        _notificationsItem = new ToolStripMenuItem("Notifications")
        {
            CheckOnClick = true,
            Checked = _config.EnableNotifications
        };
        _notificationsItem.CheckedChanged += OnNotificationsToggled;
        menu.Items.Add(_notificationsItem);

        // Auto-start toggle
        _autoStartItem = new ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = AutoStartManager.IsRegistered()
        };
        _autoStartItem.CheckedChanged += OnAutoStartToggled;
        menu.Items.Add(_autoStartItem);

        menu.Items.Add(new ToolStripSeparator());

        // Open Config
        var openConfigItem = new ToolStripMenuItem("Open Config");
        openConfigItem.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start("notepad.exe", ConfigLoader.ConfigPath); }
            catch { }
        };
        menu.Items.Add(openConfigItem);

        // Reload Config
        var reloadItem = new ToolStripMenuItem("Reload Config");
        reloadItem.Click += (_, _) =>
        {
            if (ConfigLoader.TryLoad(ConfigLoader.ConfigPath, out var fresh, msg => Console.Error.WriteLine(msg)) && fresh != null)
            {
                _engine.ReloadConfig(fresh);
            }
            else
            {
                MessageBox.Show(
                    $"Failed to reload config.json — keeping previous configuration.\nPath: {ConfigLoader.ConfigPath}",
                    "LinkManager",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        };
        menu.Items.Add(reloadItem);

        menu.Items.Add(new ToolStripSeparator());

        // Exit
        var exitItem = new ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) =>
        {
            _engine.Stop();
            Application.Exit();
        };
        menu.Items.Add(exitItem);

        return menu;
    }

    // ── Display update ────────────────────────────────────────────────────────

    private void UpdateDisplay()
    {
        if (_disposed) return;
        UpdateIcon();
        UpdateTooltip();
        UpdateStatusLabel();
        _pauseItem.Text = _engine.IsPaused ? "Resume Auto-Fallback" : "Pause Auto-Fallback";
    }

    private void UpdateIcon()
    {
        var state = DetermineSystemState();
        var oldIcon = _currentIcon;
        _currentIcon = IconRenderer.CreateIcon(state);
        _notifyIcon.Icon = _currentIcon;
        oldIcon?.Dispose();
    }

    private void UpdateTooltip()
    {
        var lines = new List<string>();

        // Header
        if (_engine.IsPaused)
            lines.Add("LinkManager — PAUSED");
        else if (_engine.IsCoolingDown)
            lines.Add("LinkManager — Switching...");
        else if (_engine.ActiveGroupPriority < 0)
            lines.Add("LinkManager — No Internet");
        else if (_engine.ActiveGroupPriority == _engine.PrimaryGroupPriority)
            lines.Add("LinkManager — Stable (Primary)");
        else
            lines.Add($"LinkManager — Backup (Group {_engine.ActiveGroupPriority})");

        lines.Add(new string('─', 24));

        // Per-adapter status
        foreach (var adapter in _engine.Adapters.OrderBy(a => a.Priority))
        {
            string icon = adapter.IsActive ? "●" : (adapter.IsHealthy ? "○" : "✕");
            string health = !adapter.IsPresent
                ? "Unplugged"
                : adapter.IsHealthy ? "Internet OK" : $"No Internet ({adapter.ConsecutiveFailures} fails)";

            string name = adapter.InterfaceName ?? adapter.Identifier;
            lines.Add($"[P{adapter.Priority}] {icon} {TruncateName(name, 16)}: {health}");
        }

        // NotifyIcon tooltip max is 128 chars — trim to be safe
        var tooltip = string.Join("\n", lines);
        if (tooltip.Length > 127) tooltip = tooltip[..127];
        _notifyIcon.Text = tooltip;
    }

    private void UpdateStatusLabel()
    {
        if (_engine.IsPaused)
            _statusItem.Text = "Status: Paused";
        else if (_engine.IsCoolingDown)
            _statusItem.Text = "Status: Switching...";
        else if (_engine.ActiveGroupPriority < 0)
            _statusItem.Text = "Status: ⚠ No Internet";
        else
            _statusItem.Text = $"Status: ✓ Active (Group {_engine.ActiveGroupPriority})";
    }

    private IconRenderer.SystemState DetermineSystemState()
        => ComputeSystemState(
            _engine.IsPaused,
            _engine.IsCoolingDown,
            _engine.ActiveGroupPriority,
            _engine.PrimaryGroupPriority);

    internal static IconRenderer.SystemState ComputeSystemState(
        bool isPaused,
        bool isCoolingDown,
        int activeGroupPriority,
        int primaryGroupPriority)
    {
        if (isPaused) return IconRenderer.SystemState.Paused;
        if (isCoolingDown) return IconRenderer.SystemState.Switching;
        if (activeGroupPriority < 0) return IconRenderer.SystemState.AllDead;
        if (activeGroupPriority == primaryGroupPriority) return IconRenderer.SystemState.PrimaryActive;
        return IconRenderer.SystemState.BackupActive;
    }

    // ── Menu event handlers ───────────────────────────────────────────────────

    private void OnPauseClicked(object? sender, EventArgs e)
    {
        _engine.SetPaused(!_engine.IsPaused);
        UpdateDisplay();
    }

    private void UpdateConfig(AppConfig newConfig)
    {
        _config = newConfig;
        _suppressMenuEvents = true;
        try
        {
            _notificationsItem.Checked = newConfig.EnableNotifications;
        }
        finally
        {
            _suppressMenuEvents = false;
        }
        UpdateDisplay();
    }

    private void OnNotificationsToggled(object? sender, EventArgs e)
    {
        if (_suppressMenuEvents) return;
        _config.EnableNotifications = _notificationsItem.Checked;
        ConfigLoader.Save(_config);
    }

    private async void OnAutoStartToggled(object? sender, EventArgs e)
    {
        if (_suppressMenuEvents || _autoStartBusy || _disposed) return;

        _autoStartBusy = true;
        _autoStartItem.Enabled = false;
        try
        {
            if (_autoStartItem.Checked)
                await AutoStartManager.Register();
            else
                await AutoStartManager.Unregister();

            _config.StartWithWindows = _autoStartItem.Checked;
            ConfigLoader.Save(_config);
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _suppressMenuEvents = true;
                try
                {
                    _autoStartItem.Checked = !_autoStartItem.Checked; // revert
                }
                finally
                {
                    _suppressMenuEvents = false;
                }
                MessageBox.Show($"Failed to update startup task:\n{ex.Message}",
                    "LinkManager", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _autoStartBusy = false;
            if (!_disposed)
                _autoStartItem.Enabled = true;
        }
    }

    // ── Utility ───────────────────────────────────────────────────────────────

    private static string TruncateName(string name, int max) =>
        name.Length <= max ? name : name[..(max - 1)] + "…";

    /// <summary>
    /// Marshals action to the UI thread using the captured SynchronizationContext.
    /// Safe to call from any background thread or timer callback.
    /// </summary>
    private void SafeInvoke(Action action)
    {
        if (_disposed) return;
        try
        {
            _syncContext.Post(_ =>
            {
                if (!_disposed)
                    action();
            }, null);
        }
        catch (InvalidOperationException)
        {
            // UI message loop already torn down
        }
    }

    // ── IDisposable ───────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _engine.OnStateChanged -= _onStateChanged;
        _engine.OnConfigReloaded -= _onConfigReloaded;
        _engine.OnSwitchCompleted -= _onSwitchCompleted;

        _notifyIcon.Visible = false;
        _currentIcon?.Dispose();
        _notifyIcon.Dispose();
        _menu.Dispose();
    }
}
