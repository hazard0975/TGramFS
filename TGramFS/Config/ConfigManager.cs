using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using TGramFS.Services;

namespace TGramFS.Config
{
    public class ConfigManager
    {
        private readonly string _configPath;
        private readonly object _lock = new object();
        private volatile AppSettings? _cachedCurrentSettings;
        private string? _cachedJson;
        private DateTime _cachedFileWriteUtc = DateTime.MinValue;
        private long _lastDiskCheckTick = 0;
        private const long DiskCheckIntervalMs = 2000;

        public ConfigManager(string? configPath = null)
        {
            if (string.IsNullOrWhiteSpace(configPath))
            {
                _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            }
            else if (!Path.IsPathRooted(configPath))
            {
                _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, configPath);
            }
            else
            {
                _configPath = configPath;
            }
        }

        public AppSettings Load()
        {
            lock (_lock)
            {
                if (!File.Exists(_configPath))
                {
                    var defaultSettings = new AppSettings();
                    SaveNoLock(defaultSettings);
                    return defaultSettings;
                }

                try
                {
                    DateTime currentWriteUtc = File.GetLastWriteTimeUtc(_configPath);
                    if (_cachedJson != null && currentWriteUtc == _cachedFileWriteUtc)
                    {
                        Interlocked.Exchange(ref _lastDiskCheckTick, Environment.TickCount64);
                        return JsonSerializer.Deserialize<AppSettings>(_cachedJson) ?? new AppSettings();
                    }

                    string json = File.ReadAllText(_configPath);
                    var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                    AppLogger.ApplySettings(settings.Logging);

                    _cachedJson = json;
                    _cachedCurrentSettings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                    _cachedFileWriteUtc = currentWriteUtc;
                    Interlocked.Exchange(ref _lastDiskCheckTick, Environment.TickCount64);
                    return settings;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Ошибка чтения конфигурации: {ex.Message}");
                    var fallback = new AppSettings();
                    AppLogger.ApplySettings(fallback.Logging);
                    return fallback;
                }
            }
        }

        public AppSettings CurrentSettings
        {
            get
            {
                var cached = _cachedCurrentSettings;
                long nowTick = Environment.TickCount64;
                if (cached != null && (nowTick - Interlocked.Read(ref _lastDiskCheckTick)) < DiskCheckIntervalMs)
                {
                    return cached;
                }

                lock (_lock)
                {
                    cached = _cachedCurrentSettings;
                    nowTick = Environment.TickCount64;
                    if (cached != null && (nowTick - Interlocked.Read(ref _lastDiskCheckTick)) < DiskCheckIntervalMs)
                    {
                        return cached;
                    }

                    if (!File.Exists(_configPath))
                    {
                        var defaultSettings = new AppSettings();
                        SaveNoLock(defaultSettings);
                        return _cachedCurrentSettings ?? defaultSettings;
                    }

                    try
                    {
                        DateTime currentWriteUtc = File.GetLastWriteTimeUtc(_configPath);
                        if (cached != null && currentWriteUtc == _cachedFileWriteUtc)
                        {
                            Interlocked.Exchange(ref _lastDiskCheckTick, nowTick);
                            return cached;
                        }

                        string json = File.ReadAllText(_configPath);
                        var snapshot = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                        AppLogger.ApplySettings(snapshot.Logging);

                        _cachedJson = json;
                        _cachedCurrentSettings = snapshot;
                        _cachedFileWriteUtc = currentWriteUtc;
                        Interlocked.Exchange(ref _lastDiskCheckTick, nowTick);
                        return snapshot;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Ошибка чтения конфигурации: {ex.Message}");
                        if (cached != null)
                        {
                            Interlocked.Exchange(ref _lastDiskCheckTick, nowTick);
                            return cached;
                        }
                        var fallback = new AppSettings();
                        AppLogger.ApplySettings(fallback.Logging);
                        return fallback;
                    }
                }
            }
        }

        public void Save(AppSettings settings)
        {
            lock (_lock)
            {
                SaveNoLock(settings);
            }
        }

        private void SaveNoLock(AppSettings settings)
        {
            try
            {
                AppLogger.ApplySettings(settings.Logging);
                var options = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(settings, options);
                File.WriteAllText(_configPath, json);

                _cachedJson = json;
                _cachedCurrentSettings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                _cachedFileWriteUtc = File.GetLastWriteTimeUtc(_configPath);
                Interlocked.Exchange(ref _lastDiskCheckTick, Environment.TickCount64);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Ошибка сохранения конфигурации: {ex.Message}");
            }
        }
    }
}
