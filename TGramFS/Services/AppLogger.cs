using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TGramFS.Services
{
    public enum LogLevel
    {
        Debug,
        Info,
        Warn,
        Error
    }

    /// <summary>
    /// Высокопроизводительный асинхронный файловый логгер с ротацией до 5 МБ.
    /// Использует неблокирующую очередь (Channel) в фоновом потоке.
    /// </summary>
    public static class AppLogger
    {
        public static bool EnableDebug { get; set; } = false;
        public static bool EnableInfo { get; set; } = true;
        public static bool EnableWarn { get; set; } = true;
        public static bool EnableError { get; set; } = true;

        public static long MaxFileSizeBytes { get; set; } = 5 * 1024 * 1024; // 5 MB
        public static int MaxArchivedFiles { get; set; } = 3;
        
        public static string LogDirectory { get; }
        public static string CurrentLogFilePath { get; }

        private static readonly Channel<string> _channel;
        private static readonly Task _workerTask;
        private static readonly CancellationTokenSource _cts = new();
        private static readonly Regex _apiHashRegex = new(@"\b[a-fA-F0-9]{32}\b", RegexOptions.Compiled);

        /// <summary>
        /// Событие перехвата внутренних логов WTelegramClient (уровень, сообщение).
        /// </summary>
        public static event Action<int, string>? OnWTelegramLog;

        static AppLogger()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            LogDirectory = Path.Combine(baseDir, "logs");
            try
            {
                Directory.CreateDirectory(LogDirectory);
            }
            catch { }

            CurrentLogFilePath = Path.Combine(LogDirectory, "app.log");

            _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
            {
                SingleReader = true
            });

            _workerTask = Task.Run(ProcessQueueAsync);

            // Визуальный разделитель между сеансами запуска в файле лога (ровно 1 пустая строка перед баннером)
            _channel.Writer.TryWrite("");
            _channel.Writer.TryWrite("====================================================================================================");
            _channel.Writer.TryWrite($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} | Telegram WebDAV & Network Drive Service ===");
            _channel.Writer.TryWrite("====================================================================================================");

            // Интеграция с внутренним логированием WTelegramClient
            WTelegram.Helpers.Log = (level, str) =>
            {
                switch (level)
                {
                    case 1:
                        Debug("WTelegram", str);
                        break;
                    case 2:
                        Info("WTelegram", str);
                        break;
                    case 3:
                        Warn("WTelegram", str);
                        break;
                    case 4:
                    default:
                        Error("WTelegram", str);
                        break;
                }

                try
                {
                    OnWTelegramLog?.Invoke(level, str);
                }
                catch { }
            };

            Info("AppLogger", $"Инициализирован файловый логгер. Путь: {CurrentLogFilePath} (лимит {MaxFileSizeBytes / 1024 / 1024} МБ, ротация до {MaxArchivedFiles} файлов).");
        }

        public static void ApplySettings(TGramFS.Config.LoggingSettings settings)
        {
            if (settings == null) return;
            EnableDebug = settings.EnableDebug;
            EnableInfo = settings.EnableInfo;
            EnableWarn = settings.EnableWarn;
            EnableError = settings.EnableError;
            MaxFileSizeBytes = Math.Max(1, settings.MaxLogFileSizeMb) * 1024L * 1024L;
            MaxArchivedFiles = Math.Clamp(settings.MaxArchivedFiles, 1, 10);
        }

        public static void ClearLogs()
        {
            try
            {
                if (File.Exists(CurrentLogFilePath))
                {
                    File.WriteAllText(CurrentLogFilePath, string.Empty);
                }
                for (int i = 1; i <= 10; i++)
                {
                    string archive = Path.Combine(LogDirectory, $"app.{i}.log");
                    if (File.Exists(archive))
                    {
                        try { File.Delete(archive); } catch { }
                    }
                }
                Info("AppLogger", "Логи успешно очищены по запросу пользователя.");
            }
            catch (Exception ex)
            {
                Error("AppLogger", "Ошибка при очистке логов", ex);
            }
        }

        public static void Debug(string category, string message) => Log(LogLevel.Debug, category, message);
        public static void Info(string category, string message) => Log(LogLevel.Info, category, message);
        public static void Warn(string category, string message, Exception? ex = null) => 
            Log(LogLevel.Warn, category, ex != null ? $"{message} | Ex: {ex.Message}" : message);
        public static void Error(string category, string message, Exception? ex = null) => 
            Log(LogLevel.Error, category, ex != null ? $"{message} | Ex: {ex.Message}\n{ex.StackTrace}" : message);

        public static void Log(LogLevel level, string category, string message)
        {
            if (level == LogLevel.Debug && !EnableDebug) return;
            if (level == LogLevel.Info && !EnableInfo) return;
            if (level == LogLevel.Warn && !EnableWarn) return;
            if (level == LogLevel.Error && !EnableError) return;

            string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            string sanitized = Sanitize(message);
            string formatted = $"[{timestamp}] [{level.ToString().ToUpperInvariant(),-5}] [{category}] {sanitized}";

            // Вывод в консоль
            Console.WriteLine(formatted);

            // Запись в неблокирующую очередь
            _channel.Writer.TryWrite(formatted);
        }

        private static string Sanitize(string input)
        {
            if (string.IsNullOrEmpty(input) || input.Length < 32) return input;
            
            // Маскируем 32-символьные шестнадцатеричные хеши (api_hash)
            return _apiHashRegex.Replace(input, "***HASH***");
        }

        private static async Task ProcessQueueAsync()
        {
            FileStream? fileStream = null;
            StreamWriter? writer = null;

            try
            {
                while (await _channel.Reader.WaitToReadAsync(_cts.Token))
                {
                    int batchCount = 0;
                    while (batchCount < 64 && _channel.Reader.TryRead(out var line))
                    {
                        try
                        {
                            EnsureWriter(ref fileStream, ref writer);
                            if (writer != null)
                            {
                                await writer.WriteLineAsync(line);
                                batchCount++;
                                if (line.Contains("] [WARN ]", StringComparison.Ordinal) ||
                                    line.Contains("] [ERROR]", StringComparison.Ordinal))
                                {
                                    break;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[AppLogger] Ошибка записи лога на диск: {ex.Message}");
                        }
                    }

                    if (batchCount > 0 && writer != null)
                    {
                        try
                        {
                            await writer.FlushAsync();
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[AppLogger] Ошибка сброса буфера лога на диск: {ex.Message}");
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                try
                {
                    if (writer != null)
                    {
                        while (_channel.Reader.TryRead(out var line))
                        {
                            writer.WriteLine(line);
                        }
                        writer.Flush();
                        writer.Dispose();
                    }
                    fileStream?.Dispose();
                }
                catch { }
            }
        }

        private static void EnsureWriter(ref FileStream? fileStream, ref StreamWriter? writer)
        {
            if (fileStream == null || writer == null)
            {
                RotateIfNeeded();
                fileStream = new FileStream(CurrentLogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                writer = new StreamWriter(fileStream, Encoding.UTF8) { AutoFlush = false };
                return;
            }

            if (fileStream.Length >= MaxFileSizeBytes)
            {
                writer.Flush();
                writer.Dispose();
                fileStream.Dispose();
                writer = null;
                fileStream = null;

                RotateIfNeeded();

                fileStream = new FileStream(CurrentLogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                writer = new StreamWriter(fileStream, Encoding.UTF8) { AutoFlush = false };
            }
        }

        private static void RotateIfNeeded()
        {
            try
            {
                if (!File.Exists(CurrentLogFilePath)) return;

                var fi = new FileInfo(CurrentLogFilePath);
                if (fi.Length < MaxFileSizeBytes) return;

                // Удаляем самый старый архив если существует
                string oldest = Path.Combine(LogDirectory, $"app.{MaxArchivedFiles}.log");
                if (File.Exists(oldest))
                {
                    try { File.Delete(oldest); } catch { }
                }

                // Сдвигаем архивы: app.2.log -> app.3.log, app.1.log -> app.2.log
                for (int i = MaxArchivedFiles - 1; i >= 1; i--)
                {
                    string source = Path.Combine(LogDirectory, $"app.{i}.log");
                    string dest = Path.Combine(LogDirectory, $"app.{i + 1}.log");
                    if (File.Exists(source))
                    {
                        try { File.Move(source, dest, true); } catch { }
                    }
                }

                // Переименовываем текущий app.log -> app.1.log
                string archive1 = Path.Combine(LogDirectory, "app.1.log");
                try { File.Move(CurrentLogFilePath, archive1, true); } catch { }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AppLogger] Ошибка ротации логов: {ex.Message}");
            }
        }

        /// <summary>
        /// Форматирует размер в байтах в человекочитаемую строку (Б, КБ, МБ, ГБ).
        /// </summary>
        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} Б";
            if (bytes < 1024 * 1024) return $"{(bytes / 1024.0):F1} КБ";
            if (bytes < 1024L * 1024L * 1024L) return $"{(bytes / (1024.0 * 1024.0)):F2} МБ";
            return $"{(bytes / (1024.0 * 1024.0 * 1024.0)):F2} ГБ";
        }

        /// <summary>
        /// Форматирует размер для логов: человекочитаемый размер с точными байтами в скобках.
        /// Например: "367.03 МБ (384 858 730 байт)" или "120 байт".
        /// </summary>
        public static string FormatSizeDetailed(long bytes)
        {
            if (bytes < 1024) return $"{bytes} байт";
            return $"{FormatBytes(bytes)} ({bytes:N0} байт)";
        }

        private static readonly object _lostFilesLock = new();
        private static readonly object _badAudioTagsLock = new();

        /// <summary>
        /// Записывает строку в отдельный человекочитаемый файл журнала утраченных файлов logs/lost_files.txt
        /// </summary>
        public static void LogLostFile(string fullPath, long size, int? tgMessageId, int? nodeId, string reason)
        {
            try
            {
                string filePath = Path.Combine(LogDirectory, "lost_files.txt");
                string sizeStr = FormatSizeDetailed(size);
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [УДАЛЁН В TELEGRAM] Путь: '{fullPath}' | Размер: {sizeStr} | TgMsgId: {tgMessageId?.ToString() ?? "null"} | NodeId: {nodeId?.ToString() ?? "null"} | Причина: {reason} | Статус: перемещен в .Trash{Environment.NewLine}";
                
                lock (_lostFilesLock)
                {
                    File.AppendAllText(filePath, line, Encoding.UTF8);
                }
            }
            catch { }
        }

        /// <summary>
        /// Записывает трек с некорректными или подозрительными аудио-тегами в отдельный журнал logs/bad_audio_tags.txt
        /// </summary>
        public static void LogBadAudioTag(string virtualPath, string? sourcePath, long size, int? tgMessageId, string? tagsSummary)
        {
            try
            {
                string filePath = Path.Combine(LogDirectory, "bad_audio_tags.txt");
                string sizeStr = FormatSizeDetailed(size);
                string src = string.IsNullOrWhiteSpace(sourcePath) ? "поток" : sourcePath;
                string tags = string.IsNullOrWhiteSpace(tagsSummary) ? "(пусто)" : tagsSummary;
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [BAD TAGS] Виртуальный путь: '{virtualPath}' | Источник: '{src}' | Размер: {sizeStr} | TgMsgId: {tgMessageId?.ToString() ?? "null"} | Теги: '{tags}'{Environment.NewLine}";

                lock (_badAudioTagsLock)
                {
                    File.AppendAllText(filePath, line, Encoding.UTF8);
                }
            }
            catch { }
        }

        public static void Shutdown()
        {
            try
            {
                Info("AppLogger", "Завершение работы сервиса и сброс буфера логов...");
                _channel.Writer.Complete();
                _cts.Cancel();
                _workerTask.Wait(1500);
            }
            catch { }
        }
    }
}
