using System.Text.Json;

namespace LinkManager.Configuration;

/// <summary>
/// Handles loading, saving, and hot-reloading of config.json.
/// </summary>
public static class ConfigLoader
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly object _watchLock = new();
    private static FileSystemWatcher? _watcher;
    private static System.Threading.Timer? _debounceTimer;
    private static bool _isWatching;

    /// <summary>
    /// Resolves the config.json path: next to the exe in production,
    /// or in the project root when running under the debugger.
    /// </summary>
    public static string ConfigPath =>
        Path.Combine(AppContext.BaseDirectory, "config.json");

    /// <summary>
    /// Loads config.json. Creates a default file if it doesn't exist.
    /// </summary>
    public static AppConfig Load()
    {
        if (!File.Exists(ConfigPath))
        {
            var defaults = new AppConfig
            {
                Adapters = new List<AdapterProfileConfig>
                {
                    new() { Identifier = "vEthernet (VMSwitch)", Priority = 0 },
                    new() { Identifier = "Wi-Fi",                Priority = 1 },
                    new() { Identifier = "Remote NDIS Compatible Device", Priority = 2 }
                }
            };
            Save(defaults);
            return defaults;
        }

        if (TryLoad(ConfigPath, out var config, msg => Console.Error.WriteLine(msg)) && config != null)
            return config;

        return new AppConfig();
    }

    /// <summary>
    /// Attempts to read and deserialize <paramref name="path"/> safely using FileShare.ReadWrite
    /// with retries on transient IOException locks. Returns false if the file cannot be read or parsed.
    /// </summary>
    public static bool TryLoad(string path, out AppConfig? config, Action<string>? log = null)
    {
        config = null;
        const int maxAttempts = 3;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var json = reader.ReadToEnd();
                var parsed = JsonSerializer.Deserialize<AppConfig>(json, _jsonOptions);
                if (parsed == null)
                {
                    log?.Invoke($"[ConfigLoader] Deserialized null config from {path}");
                    return false;
                }

                config = parsed;
                return true;
            }
            catch (IOException ex) when (attempt < maxAttempts)
            {
                log?.Invoke($"[ConfigLoader] Transient IO error reading {path} (attempt {attempt}/{maxAttempts}): {ex.Message}");
                Thread.Sleep(50 * attempt);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[ConfigLoader] Failed to load {path}: {ex.Message}");
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Saves an AppConfig back to config.json (used for persisting toggle states).
    /// </summary>
    public static void Save(AppConfig config)
    {
        try
        {
            var json = JsonSerializer.Serialize(config, _jsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ConfigLoader] Failed to save config.json: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts watching config.json for external edits.
    /// Calls <paramref name="onReloaded"/> with the fresh config only if loading succeeds.
    /// </summary>
    public static void Watch(Action<AppConfig> onReloaded)
        => Watch(ConfigPath, onReloaded, debounceMs: 300);

    internal static void Watch(string path, Action<AppConfig> onReloaded, int debounceMs = 300, Action<string>? log = null)
    {
        StopWatching();

        var dir = Path.GetDirectoryName(path)!;
        var file = Path.GetFileName(path);

        lock (_watchLock)
        {
            _isWatching = true;
            _watcher = new FileSystemWatcher(dir, file)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };

            void ScheduleReload()
            {
                lock (_watchLock)
                {
                    if (!_isWatching) return;
                    _debounceTimer?.Dispose();
                    _debounceTimer = new System.Threading.Timer(_ =>
                    {
                        lock (_watchLock)
                        {
                            if (!_isWatching) return;
                            _debounceTimer?.Dispose();
                            _debounceTimer = null;
                        }

                        if (TryLoad(path, out var fresh, log) && fresh != null)
                        {
                            lock (_watchLock)
                            {
                                if (!_isWatching) return;
                            }
                            onReloaded(fresh);
                        }
                    }, null, debounceMs, Timeout.Infinite);
                }
            }

            _watcher.Changed += (_, _) => ScheduleReload();
            _watcher.Created += (_, _) => ScheduleReload();
            _watcher.Renamed += (_, e) =>
            {
                if (string.Equals(e.Name, file, StringComparison.OrdinalIgnoreCase))
                    ScheduleReload();
            };
        }
    }

    /// <summary>Stops watching config.json and cancels any pending debounce callback.</summary>
    public static void StopWatching()
    {
        lock (_watchLock)
        {
            _isWatching = false;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _watcher?.Dispose();
            _watcher = null;
        }
    }
}
