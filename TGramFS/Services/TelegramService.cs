using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TGramFS.Config;
using TGramFS.Database;
using TGramFS.Models;
using TL;
using System.Net.Sockets;

namespace TGramFS.Services
{
    /// <summary>
    /// Исключение, сигнализирующее о временной недоступности сетевого стека или серверов Telegram (Wi-Fi, сокет, офлайн).
    /// </summary>
    public class TelegramNetworkException : IOException
    {
        public TelegramNetworkException(string message) : base(message) { }
        public TelegramNetworkException(string message, Exception innerException) : base(message, innerException) { }
    }

    public enum AuthStep
    {
        NeedsPhone,
        NeedsCode,
        Needs2FA,
        Authorized
    }

    public enum FloodWaitScope
    {
        General = 0,
        Download = 1,
        Upload = 2,
        Caption = 3,
        Background = 4,
        Forward = 5
    }

    public enum AutoBackupDeferralReason
    {
        None = 0,
        ActiveUploads = 1,
        QuotaCapResetSoon = 2,
        BackupQuotaCapReached = 3
    }

    public sealed class UploadRateLimitState
    {
        public int RequestsInLastHour { get; init; }
        public int HourlyLimit { get; init; }
        public int PreventiveThreshold { get; init; }
        public int CapThreshold { get; init; }
        public int DelayMs { get; init; }
        public bool IsWaitingNow { get; init; }
        public bool IsCapWait { get; init; }
        public string FileName { get; init; } = string.Empty;
        public DateTime? WaitUntilUtc { get; init; }
        public DateTime? WindowResetAtUtc { get; init; }
        public int InitialWaitSeconds { get; init; }
        public int? SecondsUntilWindowDecay { get; init; }
        public bool IsForward { get; init; }
    }

    public sealed class CaptionRateNoticeState
    {
        public int RequestsInLastHour { get; init; }
        public int HourlyLimit { get; init; }
        public int DelayMs { get; init; }
        public int PendingQueueCount { get; init; }
        public int? SecondsUntilWindowDecay { get; init; }
        public bool IsCapPaused { get; init; }
        public DateTime? WindowResetAtUtc { get; init; }
    }

    public enum BackgroundForwardOperationKind
    {
        VirtualCopy = 0,
        ChannelMigration = 1
    }

    public sealed class VirtualForwardProgressState
    {
        public BackgroundForwardOperationKind OperationKind { get; init; } = BackgroundForwardOperationKind.VirtualCopy;
        public bool IsActive { get; init; }
        public bool IsCompleted { get; init; }
        public int CompletedCount { get; init; }
        public int TotalCount { get; init; }
        public string TargetFolderName { get; init; } = string.Empty;
        public int HourlyRequestsCount { get; init; }
        public int HourlyLimit { get; init; }
        public int DelayMs { get; init; }
        public bool IsQuotaCapPause { get; init; }
        public DateTime? PauseUntilUtc { get; init; }
    }

    public enum BackgroundTaskKind
    {
        Captions = 0,
        VirtualForwards = 1,
        Deletions = 2,
        ChannelMigrations = 3,
        Uploads = 4,
        Downloads = 5,
        Limits = 6
    }

    public sealed class ActiveTransferSnapshot
    {
        public string FileName { get; init; } = string.Empty;
        public string FolderPath { get; init; } = "/";
        public long TransferredBytes { get; init; }
        public long TotalBytes { get; init; }
        public double BytesPerSecond { get; init; }
        public bool IsActive { get; init; }
        public string StatusText { get; init; } = string.Empty;
    }

    public sealed class BackgroundTasksSnapshot
    {
        public int CaptionsCount { get; init; }
        public int VirtualForwardsCount { get; init; }
        public int DeletionsCount { get; init; }
        public int ChannelMigrationsCount { get; init; }
        public int UploadsCount { get; init; }
        public int DownloadsCount { get; init; }
        public int ActiveFloodsCount { get; init; }
        public int TotalActiveWorkCount =>
            CaptionsCount + VirtualForwardsCount + DeletionsCount + ChannelMigrationsCount + UploadsCount + DownloadsCount;

        public bool IsCaptionsPaused { get; init; }
        public bool IsVirtualForwardsPaused { get; init; }
        public bool IsDeletionsPaused { get; init; }
        public bool IsChannelMigrationsPaused { get; init; }
        public bool IsUploadsPaused { get; init; }
        public bool IsDownloadsPaused { get; init; }
        public bool AreAllBackgroundPaused { get; init; }

        public int WriteHourlyCount { get; init; }
        public int WriteHourlyLimit { get; init; }
        public int WriteSendCount { get; init; }
        public int WriteCaptionCount { get; init; }
        public int WriteDelayMs { get; init; }
        public int? WriteDecaySeconds { get; init; }
        public int? WriteNextDelayMs { get; init; }
        public DateTime? WriteWindowResetUtc { get; init; }
        public bool IsWriteCapPaused { get; init; }
        public bool IsCaptionCapPaused { get; init; }
        public bool IsCaptionsYieldingToUploads { get; init; }

        public int ForwardHourlyCount { get; init; }
        public int ForwardHourlyLimit { get; init; }
        public int ForwardDelayMs { get; init; }
        public int? ForwardDecaySeconds { get; init; }
        public int? ForwardNextDelayMs { get; init; }
        public DateTime? ForwardWindowResetUtc { get; init; }
        public bool IsForwardCapPaused { get; init; }

        public int DeleteRpcCount { get; init; }
        public int DeleteMessageCount { get; init; }
        public DateTime? DeleteWindowResetUtc { get; init; }

        public int DownloadChunkCount { get; init; }
        public DateTime? DownloadWindowResetUtc { get; init; }

        public List<ActiveFloodBannerState> ActiveFloods { get; init; } = new();
        public List<ActiveTransferSnapshot> Uploads { get; init; } = new();
        public List<ActiveTransferSnapshot> Downloads { get; init; } = new();
    }

    public sealed class OverlayRestrictionSnapshot
    {
        public List<ActiveFloodBannerState> Floods { get; init; } = new();
        public UploadRateLimitState? QuotaCapWait { get; init; }
        public VirtualForwardProgressState? VirtualForward { get; init; }
        public VirtualForwardProgressState? ChannelMigration { get; init; }
    }

    public class TelegramUserInfo
    {
        public long Id { get; set; }
        public string? Username { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? Phone { get; set; }
        public bool IsPremium { get; set; }
        public int DcId { get; set; }
        public int FloodWaitSecondsRemaining { get; set; }

        public string FullName
        {
            get
            {
                string fn = (FirstName ?? "").Trim();
                string ln = (LastName ?? "").Trim();
                if (!string.IsNullOrEmpty(fn) && !string.IsNullOrEmpty(ln)) return $"{fn} {ln}";
                if (!string.IsNullOrEmpty(fn)) return fn;
                if (!string.IsNullOrEmpty(ln)) return ln;
                return "Без имени";
            }
        }

        public string FormattedUsername => !string.IsNullOrWhiteSpace(Username) ? $"@{Username.TrimStart('@')}" : "Не задан";

        public string FormattedPhone
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Phone)) return "Не указан";
                return Phone.StartsWith("+") ? Phone : "+" + Phone;
            }
        }

        public string PremiumDescription => IsPremium
            ? "⭐ Telegram Premium (лимит 1 файла: 4 ГБ)"
            : "Базовый аккаунт (лимит 1 файла: 2 ГБ)";

        public string DcDescription
        {
            get
            {
                return DcId switch
                {
                    1 => "DC 1 (Майами, США)",
                    2 => "DC 2 (Амстердам, Нидерланды)",
                    3 => "DC 3 (Майами, США)",
                    4 => "DC 4 (Амстердам, Нидерланды)",
                    5 => "DC 5 (Сингапур)",
                    _ => DcId > 0 ? $"DC {DcId}" : "Автоопределение"
                };
            }
        }
    }

    public sealed class PendingCaptionUpdate
    {
        public int MessageId { get; }
        public string Caption { get; }
        public long? ChannelId { get; }

        public PendingCaptionUpdate(int messageId, string caption, long? channelId = null)
        {
            MessageId = messageId;
            Caption = caption;
            ChannelId = channelId;
        }
    }

    public sealed class ActiveFloodBannerState
    {
        public FloodWaitScope Scope { get; set; }
        public DateTime FloodWaitUntilUtc { get; set; }
        public int InitialSeconds { get; set; }
        public bool IsUploadStopped { get; set; }
        public bool IsDownload { get; set; }
        public bool IsPremiumWait { get; set; }
        public string? FileName { get; set; }
        public int RemainingSeconds => Math.Max(0, (int)Math.Ceiling((FloodWaitUntilUtc - DateTime.UtcNow).TotalSeconds));
    }

    public class FileUploadResult
    {
        public int MessageId { get; set; }
        public int? PreviewMessageId { get; set; }
        public List<Models.NodePart>? Parts { get; set; }
        public List<PendingCaptionUpdate>? PendingCaptions { get; set; }
        public long? DocumentSize { get; set; }

        public FileUploadResult(
            int messageId,
            int? previewMessageId = null,
            List<Models.NodePart>? parts = null,
            List<PendingCaptionUpdate>? pendingCaptions = null,
            long? documentSize = null)
        {
            MessageId = messageId;
            PreviewMessageId = previewMessageId;
            Parts = parts;
            PendingCaptions = pendingCaptions;
            DocumentSize = documentSize;
        }

        public static implicit operator int?(FileUploadResult? res) => res?.MessageId;
    }

    public enum TelegramFolderSyncStatus
    {
        Success = 0,
        Disabled = 1,
        NotAuthorized = 2,
        NoChannelsYet = 3,
        NotFound = 4,
        FolderSlotsFull = 5,
        PeersLimitReached = 6,
        SharedChatlistUnsupported = 7,
        FloodWait = 8,
        Error = 9,
        AmbiguousDuplicate = 10
    }

    public sealed class TelegramFolderSyncResult
    {
        public TelegramFolderSyncStatus Status { get; init; }
        public string FolderTitle { get; init; } = "TGramFS";
        public int AddedCount { get; init; }
        public int TotalChannelsCount { get; init; }
        public int UserFoldersCount { get; init; }
        public int FolderLimit { get; init; } = 10;
        public bool IsSlotsFull { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>
    /// Сервис для работы с Telegram API через WTelegramClient.
    /// Управляет подключением, сессией (.session), многошаговой авторизацией и защитой от FLOOD_WAIT.
    /// </summary>
    public class TelegramService : IDisposable
    {
        private readonly ConfigManager _configManager;
        private NodeRepository? _repository;
        private AppSettings _currentSettings;
        private readonly SemaphoreSlim _floodLock = new SemaphoreSlim(1, 1);
        private static DateTime _sessionFloodWaitUntilUtc = DateTime.MinValue;
        private static DateTime _downloadFloodWaitUntilUtc = DateTime.MinValue;
        private static DateTime _captionFloodWaitUntilUtc = DateTime.MinValue;
        private static DateTime _backgroundFloodWaitUntilUtc = DateTime.MinValue;
        private static DateTime _forwardFloodWaitUntilUtc = DateTime.MinValue;
        private WTelegram.Client? _client;
        private System.Threading.CancellationTokenSource? _queueCts;

        // Координация состояния подключения и ожидания сети читателями
        private readonly object _connectionLock = new();
        private TaskCompletionSource<bool>? _connectionReadyTcs;
        private DateTime _lastConnectionFailureTime = DateTime.MinValue;
        private volatile bool _isNetworkOffline = false;

        // Очередь последовательной загрузки файлов в Telegram (Upload Queue)
        // Предотвращает конкуренцию за полосу пропускания, мерцание оверлея и FLOOD_WAIT
        private readonly SemaphoreSlim _uploadSemaphore = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _channelDeleteSemaphore = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _telegramFolderSyncLock = new SemaphoreSlim(1, 1);
        private volatile bool _folderStartupSyncCompleted = false;
        private string? _lastFolderWarningKey;
        private int _pendingUploadsCount = 0;
        private int _activeUploadPipelineCount = 0;
        private int _activeStreamingPipeUploadsCount = 0;
        private static int _activeUploadMessageRpcCount = 0;
        private static int _activeDownloadRequestCount = 0;
        private static int _activeCaptionRequestCount = 0;
        private static int _activeBackgroundRequestCount = 0;
        private static int _activeForwardRequestCount = 0;

        // Шлюзы паузы для фоновых воркеров и очередей передач
        private readonly AsyncPauseGate _captionsPauseGate = new();
        private readonly AsyncPauseGate _virtualForwardsPauseGate = new();
        private readonly AsyncPauseGate _deletionsPauseGate = new();
        private readonly AsyncPauseGate _migrationsPauseGate = new();
        private readonly AsyncPauseGate _uploadsPauseGate = new();
        private readonly AsyncPauseGate _downloadsPauseGate = new();

        private sealed class ActiveUploadEntry
        {
            public string FileName { get; init; } = string.Empty;
            public string FolderPath { get; init; } = "/";
            public long TotalBytes { get; init; }
            public long TransferredBytes;
            public bool IsActive;
            public volatile bool IsStopped;
            public DateTime LastSpeedSampleUtc = DateTime.UtcNow;
            public long LastSpeedSampleBytes;
            public double BytesPerSecond;
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, ActiveUploadEntry> _activeUploads = new();
        private long _nextUploadEntryId = 0;

        /// <summary>
        /// Количество файлов в очереди на отправку в Telegram (включая текущий передаваемый).
        /// </summary>
        public int PendingUploadsCount => _pendingUploadsCount;

        /// <summary>
        /// Признак наличия активной или ожидающей (не поставленной на паузу) отправки файлов в Telegram.
        /// </summary>
        public bool HasActiveUploads =>
            Volatile.Read(ref _activeUploadPipelineCount) > 0 ||
            (!_uploadsPauseGate.IsPaused && Volatile.Read(ref _pendingUploadsCount) > 0);

        /// <summary>
        /// Признак занятости единственного слота последовательной загрузки в Telegram.
        /// </summary>
        public bool IsUploadSlotBusy => _uploadSemaphore.CurrentCount == 0;

        /// <summary>
        /// Признак того, что слот загрузки сейчас удерживается прямой потоковой передачей (StreamingPipeStream),
        /// ожидающей данные от клиентского процесса.
        /// </summary>
        public bool HasActiveStreamingPipeUpload => Volatile.Read(ref _activeStreamingPipeUploadsCount) > 0;

        // Кэш дескрипторов документов Telegram (TL.Document) по составному ключу (channelId, messageId) для исключения межканальных коллизий
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(long channelId, int messageId), (TL.Document? document, DateTime expiresAt)> _documentCache = new();

        private sealed class CachedChunkSlot
        {
            public long StartOffset;
            public byte[] Data = Array.Empty<byte>();
            public DateTime ExpiresAt;
            public System.Collections.Generic.List<(long start, byte[] data, DateTime expiresAt)>? Fragments;
        }

        // Быстрый кольцевой кэш чанков MTProto в оперативной памяти (настраивается в UI, по умолчанию 128 МБ) для мгновенного чтения плеерами без повторных обращений к сети
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(long channelId, int messageId, long chunkIndex), CachedChunkSlot> _chunkMemoryCache = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> _resolvedMessageChannelCache = new();
        private long _cachedPrimaryChannelId;
        private DateTime _cachedPrimaryChannelExpiresUtc = DateTime.MinValue;
        private long _lastAuditCleanupTicks;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(long channelId, int messageId), SemaphoreSlim> _fileDownloadLocks = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(long channelId, int messageId), NetworkTransferAudit> _networkAudits = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LogicalFileTransferState> _logicalFileStates = new(StringComparer.OrdinalIgnoreCase);
        private const long MetadataProbeNetworkBytesLimit = 4L * 1048576L; // 4 МБ скачанных из сети — после этого для UI это уже скачивание
        private MtprotoDownloadWorkerPool? _workerPool;

        private class FileReadSequence
        {
            public long LastChunkIndex { get; set; } = -1;
            public int SequentialCount { get; set; } = 0;
            public List<(long start, long end)> ReadRanges { get; } = new();
            public long MaxContiguousReadBytes { get; set; } = 0;
            public DateTime LastReadTime { get; set; } = DateTime.UtcNow;
            public long LastLoggedChunkIndex { get; set; } = -1;
            public DateTime LastRamInfoLogUtc { get; set; } = DateTime.MinValue;
            public int SuppressedMicroReads { get; set; } = 0;
            public Dictionary<(long offset, int length), DateTime> RecentLoggedRanges { get; } = new();
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<(long channelId, int messageId), FileReadSequence> _fileReadSequences = new();
        private volatile Tuple<string, HashSet<string>>? _cachedAudioPrefetchExt;
        private volatile Tuple<string, HashSet<string>>? _cachedVideoPrefetchExt;

        public class NetworkTransferAudit
        {
            public string FileName { get; set; } = string.Empty;
            public string? FullVirtualPath { get; set; }
            public long FileSize { get; set; }
            public DateTime LastActivityTime { get; set; } = DateTime.UtcNow;
            private long _networkBytesDownloaded;
            private long _actualNetworkBytesDownloaded;
            private long _ramBytesDelivered;
            private int _completionLogged;
            private int _metadataCompletedLogged;
            private int _streamingStarted;

            private readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> _receivedChunkIndexes = new();
            private readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> _chunkBytesAccumulator = new();

            public void TouchActivity() => LastActivityTime = DateTime.UtcNow;

            public int TotalChunks => FileSize > 0 ? (int)Math.Ceiling((double)FileSize / 1048576.0) : 1;
            public int ReceivedChunksCount => _receivedChunkIndexes.Count;
            public string ProgressSummary
            {
                get
                {
                    double pct = TotalChunks > 0 ? (double)ReceivedChunksCount * 100.0 / TotalChunks : 100.0;
                    return $"Скачано {ReceivedChunksCount} из {TotalChunks} чанков ({pct:0.#}%)";
                }
            }

            public void AddNetworkBytes(long bytes)
            {
                TouchActivity();
                Interlocked.Add(ref _networkBytesDownloaded, bytes);
            }

            public long AddActualNetworkBytes(long bytes)
            {
                TouchActivity();
                return Interlocked.Add(ref _actualNetworkBytesDownloaded, bytes);
            }

            public void AddRamBytes(long bytes)
            {
                TouchActivity();
                Interlocked.Add(ref _ramBytesDelivered, bytes);
            }

            public long NetworkBytes => Interlocked.Read(ref _networkBytesDownloaded);
            public long ActualNetworkBytes => Interlocked.Read(ref _actualNetworkBytesDownloaded);
            public long RamBytes => Interlocked.Read(ref _ramBytesDelivered);

            /// <summary>
            /// Помечает диапазон байт как полученный. Чанк отмечается как завершенный при получении 100% байт данного блока (в том числе слайсами по 256 КБ).
            /// Возвращает true, если получены ВСЕ чанки файла (100% загрузка).
            /// </summary>
            public bool MarkRangeReceived(long offset, long length)
            {
                TouchActivity();
                if (FileSize <= 0) return true;
                if (length <= 0) return IsAllChunksReceived();

                int total = TotalChunks;
                long endPos = Math.Min(FileSize, offset + length);
                if (endPos <= offset) return IsAllChunksReceived();

                int startChunk = (int)(offset / 1048576);
                int endChunk = (int)((endPos - 1) / 1048576);

                for (int i = startChunk; i <= endChunk && i < total; i++)
                {
                    if (i >= 0)
                    {
                        long chunkStart = (long)i * 1048576;
                        long chunkEnd = Math.Min(FileSize, chunkStart + 1048576);
                        long expectedChunkBytes = chunkEnd - chunkStart;

                        // Считаем пересечение диапазона с данным чанком
                        long overlapStart = Math.Max(offset, chunkStart);
                        long overlapEnd = Math.Min(endPos, chunkEnd);
                        long overlapBytes = Math.Max(0, overlapEnd - overlapStart);

                        if (overlapBytes > 0)
                        {
                            long accumulated = _chunkBytesAccumulator.AddOrUpdate(i, overlapBytes, (_, old) => old + overlapBytes);
                            if (accumulated >= expectedChunkBytes || (offset <= chunkStart && endPos >= chunkEnd))
                            {
                                _receivedChunkIndexes.TryAdd(i, true);
                            }
                        }
                    }
                }

                return IsAllChunksReceived();
            }

            public bool IsAllChunksReceived()
            {
                if (FileSize <= 0) return true;
                return _receivedChunkIndexes.Count >= TotalChunks;
            }

            public bool LogMetadataCompletedOnce()
            {
                return Interlocked.CompareExchange(ref _metadataCompletedLogged, 1, 0) == 0;
            }

            public bool LogCompletionOnce()
            {
                if (Interlocked.CompareExchange(ref _completionLogged, 1, 0) == 0)
                {
                    long net = NetworkBytes;
                    long ram = RamBytes;
                    double ratio = FileSize > 0 ? (double)net / FileSize : 1.0;
                    string verdict;
                    if (ratio <= 1.05)
                        verdict = "1.00x (Идеально — 0% дублирования)";
                    else if (ratio <= 1.25)
                        verdict = $"{ratio:F2}x (Допустимо — остаток хвоста чанка)";
                    else
                        verdict = $"{ratio:F2}x (ВНИМАНИЕ — обнаружено избыточное дублирование сетевых запросов!)";

                    string pathTag = !string.IsNullOrEmpty(FullVirtualPath) ? $" ({FullVirtualPath})" : "";
                    string msg = $"[NetworkAudit] Завершено для '{FileName}'{pathTag}: Размер: {FileSize:N0} б ({FileSize / 1048576.0:F2} МБ) | Из сети TG: {net:N0} б ({net / 1048576.0:F2} МБ) | Из ОЗУ: {ram:N0} б ({ram / 1048576.0:F2} МБ) | Эффективность сети: {verdict}";

                    if (ratio > 1.25)
                        AppLogger.Warn("TelegramService", msg);
                    else
                        AppLogger.Info("TelegramService", msg);

                    return true;
                }
                return false;
            }

            public void ResetCompletion()
            {
                Interlocked.Exchange(ref _completionLogged, 0);
            }

            public bool HasStreamingStarted => Volatile.Read(ref _streamingStarted) != 0;

            public void MarkStreamingStarted()
            {
                Interlocked.Exchange(ref _streamingStarted, 1);
            }
        }

        private sealed class LogicalFileTransferState
        {
            public DateTime LastActivityTime { get; set; } = DateTime.UtcNow;
            private int _metadataCompleted;
            private int _downloadActive;
            private long _networkBytesDownloaded;

            public void TouchActivity() => LastActivityTime = DateTime.UtcNow;
            public bool IsMetadataCompleted => Volatile.Read(ref _metadataCompleted) != 0;
            public bool TryMarkMetadataCompletedOnce() => Interlocked.CompareExchange(ref _metadataCompleted, 1, 0) == 0;
            public bool IsDownloadActive => Volatile.Read(ref _downloadActive) != 0;
            public void MarkDownloadActive() => Interlocked.Exchange(ref _downloadActive, 1);
            public long NetworkBytes => Interlocked.Read(ref _networkBytesDownloaded);

            public long AddNetworkBytes(long bytes)
            {
                TouchActivity();
                return Interlocked.Add(ref _networkBytesDownloaded, bytes);
            }
        }

        private static string BuildLogicalFileKey(string? fullVirtualPath, int? nodeId, long channelId, int messageId)
        {
            if (!string.IsNullOrEmpty(fullVirtualPath))
                return $"path:{fullVirtualPath}";
            if (nodeId.HasValue && nodeId.Value > 0)
                return $"node:{nodeId.Value}";
            return $"msg:{channelId}:{messageId}";
        }

        private LogicalFileTransferState GetOrAddLogicalFileState(string logicalFileKey, DateTime now, int cacheTtlMinutes)
        {
            if (_logicalFileStates.TryGetValue(logicalFileKey, out var existing) && (now - existing.LastActivityTime).TotalMinutes > cacheTtlMinutes)
            {
                _logicalFileStates.TryRemove(logicalFileKey, out _);
            }
            var state = _logicalFileStates.GetOrAdd(logicalFileKey, _ => new LogicalFileTransferState());
            state.TouchActivity();
            return state;
        }

        private void StoreChunkInMemoryCache(long channelId, int messageId, long chunkOffset, byte[] raw, int cacheTtlMinutes)
        {
            EnsureChunkCacheCapacity();
            long chunkIndex = chunkOffset / 1048576;
            long megaStart = chunkIndex * 1048576;
            var expiresAt = DateTime.UtcNow.AddMinutes(cacheTtlMinutes);
            var key = (channelId, messageId, chunkIndex);

            var slot = _chunkMemoryCache.GetOrAdd(key, _ => new CachedChunkSlot());
            lock (slot)
            {
                // Если пришел полный 1 МБ блок (>= 1048576 байт), сразу сохраняем монолитный буфер
                if (raw.Length >= 1048576)
                {
                    slot.StartOffset = chunkOffset;
                    slot.Data = raw;
                    slot.ExpiresAt = expiresAt;
                    slot.Fragments = null;
                    return;
                }

                // Собираем существующие фрагменты этого же 1 МБ блока для интервального слияния
                var fragmentsToMerge = new System.Collections.Generic.List<(long start, byte[] data, DateTime expiresAt)>
                {
                    (chunkOffset, raw, expiresAt)
                };

                if (slot.Fragments != null)
                {
                    foreach (var frag in slot.Fragments)
                    {
                        if (frag.start != chunkOffset && frag.start >= megaStart && frag.start < megaStart + 1048576 && frag.data != null && frag.data.Length > 0)
                        {
                            fragmentsToMerge.Add(frag);
                        }
                    }
                }
                else if (slot.Data != null && slot.Data.Length > 0 && slot.StartOffset != chunkOffset && slot.StartOffset >= megaStart && slot.StartOffset < megaStart + 1048576)
                {
                    fragmentsToMerge.Add((slot.StartOffset, slot.Data, slot.ExpiresAt));
                }

                if (fragmentsToMerge.Count > 1)
                {
                    fragmentsToMerge.Sort((a, b) => a.start.CompareTo(b.start));

                    long mergedStart = fragmentsToMerge[0].start;
                    long mergedEnd = fragmentsToMerge[0].start + fragmentsToMerge[0].data.Length;
                    bool canMergeAll = true;

                    for (int i = 1; i < fragmentsToMerge.Count; i++)
                    {
                        if (fragmentsToMerge[i].start <= mergedEnd)
                        {
                            mergedEnd = Math.Max(mergedEnd, fragmentsToMerge[i].start + fragmentsToMerge[i].data.Length);
                        }
                        else
                        {
                            canMergeAll = false;
                            break;
                        }
                    }

                    if (canMergeAll)
                    {
                        int mergedLength = (int)(mergedEnd - mergedStart);
                        byte[] mergedBuffer = new byte[mergedLength];
                        foreach (var frag in fragmentsToMerge)
                        {
                            int destOffset = (int)(frag.start - mergedStart);
                            Buffer.BlockCopy(frag.data, 0, mergedBuffer, destOffset, frag.data.Length);
                        }

                        slot.StartOffset = mergedStart;
                        slot.Data = mergedBuffer;
                        slot.ExpiresAt = expiresAt;
                        slot.Fragments = null;
                        return;
                    }

                    slot.StartOffset = 0;
                    slot.Data = Array.Empty<byte>();
                    slot.ExpiresAt = expiresAt;
                    slot.Fragments = fragmentsToMerge;
                    return;
                }

                slot.StartOffset = chunkOffset;
                slot.Data = raw;
                slot.ExpiresAt = expiresAt;
                slot.Fragments = null;
            }
        }

        private bool TryGetFromMemoryCache(long channelId, int messageId, long pos, out byte[]? data, out int offsetInChunk)
        {
            long chunkIndex = pos / 1048576;
            if (_chunkMemoryCache.TryGetValue((channelId, messageId, chunkIndex), out var slot))
            {
                var now = DateTime.UtcNow;
                lock (slot)
                {
                    if (slot.Fragments != null)
                    {
                        for (int i = 0; i < slot.Fragments.Count; i++)
                        {
                            var frag = slot.Fragments[i];
                            if (pos >= frag.start && pos < frag.start + frag.data.Length && frag.expiresAt > now)
                            {
                                data = frag.data;
                                offsetInChunk = (int)(pos - frag.start);
                                return true;
                            }
                        }
                    }
                    else if (slot.Data.Length > 0 && pos >= slot.StartOffset && pos < slot.StartOffset + slot.Data.Length && slot.ExpiresAt > now)
                    {
                        data = slot.Data;
                        offsetInChunk = (int)(pos - slot.StartOffset);
                        return true;
                    }
                }
            }

            data = null;
            offsetInChunk = 0;
            return false;
        }

        private void EnsureChunkCacheCapacity()
        {
            int maxChunks = 128; // По умолчанию 128 МБ в ОЗУ
            try
            {
                int configMb = _configManager?.CurrentSettings?.Server?.MemoryCacheSizeMb ?? 128;
                maxChunks = Math.Max(16, configMb); // 1 чанк = 1 МБ
            }
            catch { }

            if (_chunkMemoryCache.Count > maxChunks)
            {
                var now = DateTime.UtcNow;
                foreach (var key in _chunkMemoryCache.Keys)
                {
                    if (_chunkMemoryCache.TryGetValue(key, out var item))
                    {
                        DateTime exp;
                        lock (item) { exp = item.ExpiresAt; }
                        if (exp <= now)
                        {
                            _chunkMemoryCache.TryRemove(key, out _);
                        }
                    }
                }
                if (_chunkMemoryCache.Count > maxChunks)
                {
                    int toRemove = Math.Max(8, _chunkMemoryCache.Count - maxChunks);
                    var oldest = _chunkMemoryCache
                        .Select(k =>
                        {
                            DateTime exp;
                            lock (k.Value) { exp = k.Value.ExpiresAt; }
                            return (k.Key, exp);
                        })
                        .OrderBy(x => x.exp)
                        .Take(toRemove)
                        .ToList();
                    foreach (var entry in oldest)
                    {
                        _chunkMemoryCache.TryRemove(entry.Key, out _);
                    }
                }
            }
        }

        /// <summary>
        /// Ограничивает размер словарей аудита передачи и контекстов чтения в ОЗУ (LRU + TTL).
        /// Вызывается с троттлингом (не чаще раза в 30 секунд или при переполнении), чтобы не тормозить частые точечные чтения из ОЗУ.
        /// </summary>
        private void EnsureAuditCacheCapacity()
        {
            const int maxAudits = 100;
            long nowTicks = DateTime.UtcNow.Ticks;
            long lastTicks = Interlocked.Read(ref _lastAuditCleanupTicks);
            if (_networkAudits.Count <= maxAudits && (nowTicks - lastTicks) < TimeSpan.FromSeconds(30).Ticks)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _lastAuditCleanupTicks, nowTicks, lastTicks) != lastTicks && _networkAudits.Count <= maxAudits)
            {
                return;
            }

            var now = new DateTime(nowTicks, DateTimeKind.Utc);
            int ttlMinutes = Math.Max(15, _currentSettings?.Server?.ChunkMemoryCacheTtlMinutes ?? 30);

            // 1. Очистка по TTL (неактивность дольше ttlMinutes)
            foreach (var kvp in _networkAudits)
            {
                if ((now - kvp.Value.LastActivityTime).TotalMinutes > ttlMinutes)
                {
                    if (_networkAudits.TryRemove(kvp.Key, out _))
                    {
                        _fileReadSequences.TryRemove(kvp.Key, out _);
                        _fileDownloadLocks.TryRemove(kvp.Key, out _);
                    }
                }
            }

            // 2. Вытеснение самых старых по LRU при превышении лимита maxAudits
            if (_networkAudits.Count > maxAudits)
            {
                var oldest = _networkAudits.OrderBy(k => k.Value.LastActivityTime).Take(_networkAudits.Count - maxAudits).ToList();
                foreach (var kvp in oldest)
                {
                    if (_networkAudits.TryRemove(kvp.Key, out _))
                    {
                        _fileReadSequences.TryRemove(kvp.Key, out _);
                        _fileDownloadLocks.TryRemove(kvp.Key, out _);
                    }
                }
            }

            // 2б. Очистка состояний логических файлов (TTL + LRU)
            foreach (var kvp in _logicalFileStates)
            {
                if ((now - kvp.Value.LastActivityTime).TotalMinutes > ttlMinutes)
                {
                    _logicalFileStates.TryRemove(kvp.Key, out _);
                }
            }
            if (_logicalFileStates.Count > maxAudits)
            {
                var oldestLogical = _logicalFileStates.OrderBy(k => k.Value.LastActivityTime).Take(_logicalFileStates.Count - maxAudits).ToList();
                foreach (var kvp in oldestLogical)
                {
                    _logicalFileStates.TryRemove(kvp.Key, out _);
                }
            }

            // 3. Очистка устаревших дескрипторов документов Telegram
            foreach (var docKvp in _documentCache)
            {
                if (docKvp.Value.expiresAt <= now)
                {
                    _documentCache.TryRemove(docKvp.Key, out _);
                }
            }
        }

        public bool IsAuthorized { get; private set; }
        public AuthStep CurrentStep { get; private set; } = AuthStep.NeedsPhone;
        public TelegramUserInfo? CurrentUser { get; private set; }
        public string? LastError { get; private set; }

        /// <summary>
        /// Событие успешного установления или восстановления соединения с дата-центром Telegram (Connected to DC).
        /// </summary>
        public event Action? OnConnectionRestored;

        /// <summary>
        /// Событие прогресса загрузки файла в Telegram (имя файла, передано байт, всего байт).
        /// </summary>
        public event Action<string, long, long>? OnUploadProgress;

        public void TriggerUploadProgress(string fileName, long current, long total)
        {
            OnUploadProgress?.Invoke(fileName, current, total);
        }

        /// <summary>
        /// Событие завершения загрузки файла в Telegram.
        /// </summary>
        public event Action<string>? OnUploadCompleted;

        public void TriggerUploadCompleted(string fileName)
        {
            OnUploadCompleted?.Invoke(fileName);
        }

        /// <summary>
        /// Событие отмены загрузки файла в Telegram (пользователь нажал отмену в Проводнике).
        /// </summary>
        public event Action<string>? OnUploadCanceled;

        public void TriggerUploadCanceled(string fileName)
        {
            OnUploadCanceled?.Invoke(fileName);
        }

        /// <summary>
        /// Событие прогресса скачивания файла из Telegram (имя файла, позиция/скачано байт, всего байт, реально скачано из сети байт для расчёта скорости или null).
        /// </summary>
        public event Action<string, long, long, long?>? OnDownloadProgress;

        /// <summary>
        /// Событие запроса метаданных / тегов файла из Telegram.
        /// </summary>
        public event Action<string, long, long>? OnMetadataProgress;

        /// <summary>
        /// Событие завершения получения метаданных файла.
        /// </summary>
        public event Action<string>? OnMetadataCompleted;

        /// <summary>
        /// Событие кэширования отдельных чанков / метаданных / тегов файла в ОЗУ.
        /// </summary>
        public event Action<string, long, long>? OnChunkCached;

        /// <summary>
        /// Событие завершения скачивания файла из Telegram.
        /// </summary>
        public event Action<string>? OnDownloadCompleted;

        /// <summary>
        /// Событие фиксации FLOOD_WAIT / FLOOD_PREMIUM_WAIT (осталось секунд, остановлена ли отправка, имя файла/операции, операция скачивания, контур очереди, признак FLOOD_PREMIUM_WAIT).
        /// </summary>
        public event Action<int, bool, string?, bool, FloodWaitScope, bool>? OnFloodWaitDetected;

        /// <summary>
        /// Событие превентивного замедления исходящих отправок при приближении к часовому лимиту (~2000 запросов/час).
        /// </summary>
        public event Action<UploadRateLimitState?>? OnUploadRatePacingChanged;

        /// <summary>
        /// Однократное/ступенчатое уведомление о переходе фоновой очереди подписей в режим часового замедления (> 1500/час).
        /// </summary>
        public event Action<CaptionRateNoticeState>? OnCaptionRateTierReached;

        /// <summary>
        /// Событие прогресса фонового пакетного форвардинга виртуальных копий (pending_virtual_forwards).
        /// </summary>
        public event Action<VirtualForwardProgressState?>? OnVirtualForwardProgressChanged;

        /// <summary>
        /// Событие прогресса фонового перемещения / миграции файлов между каналами (pending_channel_migrations).
        /// </summary>
        public event Action<VirtualForwardProgressState?>? OnChannelMigrationProgressChanged;

        /// <summary>
        /// Фоновое предупреждение при синхронизации папки Telegram (сообщение, критическая ли ошибка).
        /// </summary>
        public event Action<string, bool>? OnTelegramFolderWarning;

        /// <summary>
        /// Уведомление об ошибке чтения / рассинхроне размера файла (имя файла, текст сообщения).
        /// Троттлится по (channelId, messageId), чтобы не спамить системными баллонами.
        /// </summary>
        public event Action<string, string>? OnFileReadError;

        /// <summary>
        /// Уведомление об ошибке записи / отклонении частичной правки (имя файла, текст сообщения).
        /// Троттлится по (channelId, messageId), чтобы не спамить системными баллонами.
        /// </summary>
        public event Action<string, string>? OnFileWriteError;

        private readonly System.Collections.Concurrent.ConcurrentDictionary<(long ChannelId, int MessageId), DateTime> _lastFileReadErrorBalloonUtc = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(long ChannelId, int MessageId), DateTime> _lastFileWriteErrorBalloonUtc = new();

        private void NotifyFileReadError(long channelId, int messageId, string fileName, string message)
        {
            NotifyThrottledBalloon(_lastFileReadErrorBalloonUtc, channelId, messageId, fileName, message, OnFileReadError);
        }

        public void NotifyFileWriteError(long channelId, int messageId, string fileName, string message)
        {
            NotifyThrottledBalloon(_lastFileWriteErrorBalloonUtc, channelId, messageId, fileName, message, OnFileWriteError);
        }

        private static void NotifyThrottledBalloon(
            System.Collections.Concurrent.ConcurrentDictionary<(long ChannelId, int MessageId), DateTime> cache,
            long channelId,
            int messageId,
            string fileName,
            string message,
            Action<string, string>? handler)
        {
            var now = DateTime.UtcNow;
            var key = (channelId, messageId);
            if (cache.TryGetValue(key, out var lastShown) && (now - lastShown).TotalSeconds < 60)
            {
                return;
            }
            if (cache.Count > 200)
            {
                foreach (var kv in cache)
                {
                    if ((now - kv.Value).TotalMinutes >= 5)
                    {
                        cache.TryRemove(kv.Key, out _);
                    }
                }
            }
            cache[key] = now;
            handler?.Invoke(fileName, message);
        }

        private void CheckDocumentSizeMismatch(long effectiveChannelId, int messageId, string fileName, long dbTotalFileSize, long telegramDocumentSize)
        {
            if (dbTotalFileSize > 0 && telegramDocumentSize > 0 && dbTotalFileSize != telegramDocumentSize)
            {
                string msg = $"Несовпадение размера '{fileName}' (ID {messageId}): в БД {dbTotalFileSize:N0} б, в Telegram {telegramDocumentSize:N0} б.";
                AppLogger.Warn("TelegramService", msg);
                NotifyFileReadError(effectiveChannelId, messageId, fileName, msg);
            }
        }

        public bool HasCompletedFolderStartupSync => _folderStartupSyncCompleted;

        public void ResetFolderSyncState()
        {
            _folderStartupSyncCompleted = false;
            _lastFolderWarningKey = null;
        }

        private CancellationTokenSource? _reconnectWaitCts;
        private readonly object _reconnectWaitLock = new();
        private DateTime _lastSuccessfulTrafficTime = DateTime.MinValue;
        private static TelegramService? _activeInstance;
        private static string? _activeUploadFileName;
        private static string? _activeForwardFileName;
        private static volatile bool _activeForwardAllowHardStop;

        public TelegramService(ConfigManager configManager, NodeRepository? repository = null)
        {
            _activeInstance = this;
            _configManager = configManager;
            _repository = repository;
            _currentSettings = _configManager.Load();
            AppLogger.OnWTelegramLog += HandleWTelegramLog;
            try
            {
                System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
                System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            }
            catch { }
            StartCaptionQueueWorker();
            StartDeletionQueueWorker();
            StartChannelMigrationQueueWorker();
            StartVirtualForwardQueueWorker();
            LoadPersistedFloodState();
            LoadPersistedRateState();
        }

        private void WakeUpReconnectWait(string reason)
        {
            try
            {
                lock (_reconnectWaitLock)
                {
                    _reconnectWaitCts?.Cancel();
                }
            }
            catch { }
        }

        private void OnNetworkAvailabilityChanged(object? sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
        {
            _lastConnectionFailureTime = DateTime.MinValue;
            if (e.IsAvailable)
            {
                _isNetworkOffline = false;
                if (_client != null && IsAuthorized && (DateTime.UtcNow - _lastSuccessfulTrafficTime).TotalSeconds < 15)
                {
                    return;
                }
                WakeUpReconnectWait("появление сетевого подключения");
                TriggerReactorReconnect("восстановление сетевого интерфейса Windows");
            }
            else
            {
                _isNetworkOffline = true;
                WakeUpReconnectWait("отключение сетевого интерфейса Windows");
            }
        }

        private void OnNetworkAddressChanged(object? sender, EventArgs e)
        {
            _lastConnectionFailureTime = DateTime.MinValue;
            _isNetworkOffline = false;
            if (_client != null && IsAuthorized && (DateTime.UtcNow - _lastSuccessfulTrafficTime).TotalSeconds < 15)
            {
                return;
            }
            WakeUpReconnectWait("изменение сетевых адресов/маршрутов");
            TriggerReactorReconnect("изменение сетевых адресов/маршрутов");
        }

        private void HandleWTelegramLog(int level, string str)
        {
            if (!string.IsNullOrEmpty(str) && (str.Contains("Pong") || str.Contains("RpcResult") || str.Contains("Connected to DC") || str.Contains("Receiving Updates")))
            {
                _lastSuccessfulTrafficTime = DateTime.UtcNow;
            }

            if (!string.IsNullOrEmpty(str) && str.Contains("FLOOD_", StringComparison.Ordinal))
            {
                var match = FloodWaitLogRegex.Match(str);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int waitSeconds) && waitSeconds > 0)
                {
                    bool isPremiumWait = str.Contains("FLOOD_PREMIUM_WAIT_", StringComparison.Ordinal);
                    int activeUploads = Volatile.Read(ref _activeUploadPipelineCount);
                    int activeUploadMsgs = Volatile.Read(ref _activeUploadMessageRpcCount);
                    int activeDownloads = Volatile.Read(ref _activeDownloadRequestCount);
                    int activeCaptions = Volatile.Read(ref _activeCaptionRequestCount);
                    int activeBackground = Volatile.Read(ref _activeBackgroundRequestCount);
                    int activeForwards = Volatile.Read(ref _activeForwardRequestCount);

                    // FLOOD_PREMIUM_WAIT — ограничитель скорости передачи медиа-чанков для аккаунтов без Premium.
                    // Не учитываем его в адаптивных паузах, HardStop и часовых квотах — только выводим точный код в плашке и логе.
                    if (isPremiumWait)
                    {
                        if (activeUploads > 0)
                        {
                            RegisterUploadChunkFloodWait(waitSeconds, "WTelegram", _activeUploadFileName, isPremiumWait: true);
                        }
                        else if (activeDownloads > 0)
                        {
                            RegisterDownloadChunkFloodWait(waitSeconds, "WTelegram", fileName: null, isPremiumWait: true);
                        }
                        else if (IsAuthorized)
                        {
                            RecordFloodStateAndPersist(waitSeconds, isUploadStopped: false, fileName: null, isDownload: false, scope: FloodWaitScope.General, isPremiumWait: true);
                            NotifyFloodWaitBanner(waitSeconds, isUploadStopped: false, fileName: null, isDownload: false, scope: FloodWaitScope.General, isPremiumWait: true);
                        }
                    }
                    // Для длительных обычных FLOOD_WAIT (> 60 сек) WTelegramClient сам выбрасывает RpcException в вызывающий метод,
                    // где точный catch (420) выставит правильный контур очереди без риска ложной атрибуции.
                    else if (waitSeconds > UploadHardStopThresholdSeconds)
                    {
                        if ((activeUploadMsgs > 0 || activeUploads > 0) && activeDownloads == 0 && activeCaptions == 0 && activeBackground == 0 && activeForwards == 0)
                        {
                            RegisterUploadFloodWait(waitSeconds, "WTelegram", _activeUploadFileName);
                        }
                        else if (activeForwards > 0 && activeUploads == 0 && activeUploadMsgs == 0 && activeDownloads == 0 && activeCaptions == 0 && activeBackground == 0)
                        {
                            RegisterForwardFloodWait(waitSeconds, "WTelegram", _activeForwardFileName, allowHardStop: _activeForwardAllowHardStop);
                        }
                        else if (activeUploads == 0 && activeUploadMsgs == 0 && activeDownloads == 0 && activeCaptions == 0 && activeBackground == 0 && activeForwards == 0 && IsAuthorized)
                        {
                            RecordFloodStateAndPersist(waitSeconds, isUploadStopped: false, fileName: null, isDownload: false, scope: FloodWaitScope.General, isPremiumWait: false);
                            NotifyFloodWaitBanner(waitSeconds, isUploadStopped: false, fileName: null, isDownload: false, scope: FloodWaitScope.General, isPremiumWait: false);
                        }
                    }
                    else
                    {
                        if (activeUploadMsgs > 0 && activeDownloads == 0 && activeCaptions == 0 && activeBackground == 0 && activeForwards == 0)
                        {
                            RegisterUploadFloodWait(waitSeconds, "WTelegram", _activeUploadFileName);
                        }
                        else if (activeForwards > 0 && activeUploadMsgs == 0 && activeDownloads == 0 && activeCaptions == 0 && activeBackground == 0)
                        {
                            RegisterForwardFloodWait(waitSeconds, "WTelegram", _activeForwardFileName, allowHardStop: _activeForwardAllowHardStop);
                        }
                        else if (activeDownloads > 0 && activeUploadMsgs == 0 && activeCaptions == 0 && activeBackground == 0 && activeForwards == 0)
                        {
                            RecordFloodStateAndPersist(waitSeconds, isUploadStopped: false, fileName: null, isDownload: true, scope: FloodWaitScope.Download, isPremiumWait: false);
                            NotifyFloodWaitBanner(waitSeconds, isUploadStopped: false, fileName: null, isDownload: true, scope: FloodWaitScope.Download, isPremiumWait: false);
                        }
                        else if (activeCaptions > 0 && activeUploadMsgs == 0 && activeDownloads == 0 && activeBackground == 0 && activeForwards == 0)
                        {
                            TriggerCaptionFloodWait(waitSeconds, "WTelegram (автоожидание)");
                        }
                        else if (activeBackground > 0 && activeUploadMsgs == 0 && activeDownloads == 0 && activeCaptions == 0 && activeForwards == 0)
                        {
                            TriggerBackgroundFloodWait(waitSeconds, "WTelegram (фоновая операция)");
                        }
                        else if (activeUploadMsgs > 0)
                        {
                            RegisterUploadFloodWait(waitSeconds, "WTelegram", _activeUploadFileName);
                            if (activeCaptions > 0)
                            {
                                TriggerCaptionFloodWait(waitSeconds, "WTelegram (совместно с отправкой)");
                            }
                        }
                        else if (activeForwards > 0)
                        {
                            RegisterForwardFloodWait(waitSeconds, "WTelegram", _activeForwardFileName, allowHardStop: _activeForwardAllowHardStop);
                            if (activeCaptions > 0)
                            {
                                TriggerCaptionFloodWait(waitSeconds, "WTelegram (совместно с пересылкой)");
                            }
                        }
                        else if (activeDownloads > 0)
                        {
                            RecordFloodStateAndPersist(waitSeconds, isUploadStopped: false, fileName: null, isDownload: true, scope: FloodWaitScope.Download, isPremiumWait: false);
                            NotifyFloodWaitBanner(waitSeconds, isUploadStopped: false, fileName: null, isDownload: true, scope: FloodWaitScope.Download, isPremiumWait: false);
                            if (activeCaptions > 0)
                            {
                                TriggerCaptionFloodWait(waitSeconds, "WTelegram (совместно со скачиванием)");
                            }
                        }
                        else if (activeCaptions > 0)
                        {
                            TriggerCaptionFloodWait(waitSeconds, "WTelegram (автоожидание)");
                        }
                        else if (activeBackground > 0)
                        {
                            TriggerBackgroundFloodWait(waitSeconds, "WTelegram (фоновая операция)");
                        }
                        else if (activeUploads > 0)
                        {
                            RegisterUploadChunkFloodWait(waitSeconds, "WTelegram", _activeUploadFileName, isPremiumWait: false);
                        }
                        else if (IsAuthorized)
                        {
                            RecordFloodStateAndPersist(waitSeconds, isUploadStopped: false, fileName: null, isDownload: false, scope: FloodWaitScope.General, isPremiumWait: false);
                            NotifyFloodWaitBanner(waitSeconds, isUploadStopped: false, fileName: null, isDownload: false, scope: FloodWaitScope.General, isPremiumWait: false);
                        }
                    }
                }
            }

            if (level == 2 && !string.IsNullOrEmpty(str) && str.Contains("Connected to DC", StringComparison.OrdinalIgnoreCase))
            {
                if (IsAuthorized)
                {
                    OnConnectionRestored?.Invoke();
                }
            }
        }

        /// <summary>
        /// Быстрая проверка живости сокета или провоцирование реактора WTelegram на переподключение после сна.
        /// </summary>
        public async Task PingOrReconnectAsync()
        {
            ClearPersistedFloodStateIfExpired();
            WakeFloodWaitDelaysOnResume();

            if (_client == null || !IsAuthorized)
            {
                AppLogger.Info("TelegramService", "Клиент Telegram не подключен/не авторизован при пробуждении. Запуск восстановления...");
                TriggerReactorReconnect("пробуждение системы при неактивном клиенте");
                return;
            }

            try
            {
                var pingTask = _client.Help_GetNearestDc();
                if (await Task.WhenAny(pingTask, Task.Delay(5000)) == pingTask)
                {
                    await pingTask;
                    _lastSuccessfulTrafficTime = DateTime.UtcNow;
                    AppLogger.Info("TelegramService", "Проверка связи с Telegram после сна успешна: сокет активен.");
                }
                else
                {
                    AppLogger.Warn("TelegramService", "Таймаут (5 сек) проверки связи с Telegram после сна. Запуск процедуры самовосстановления...");
                    TriggerReactorReconnect("таймаут сокета при проверке после сна");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TelegramService", $"Проверка соединения Telegram после сна выявила сбой сокета: {ex.Message}. Запуск восстановления...");
                TriggerReactorReconnect($"сбой сокета при проверке после сна: {ex.Message}");
            }
        }

        public void SetRepository(NodeRepository repository)
        {
            _repository = repository;
            StartCaptionQueueWorker();
            StartDeletionQueueWorker();
            StartChannelMigrationQueueWorker();
            StartVirtualForwardQueueWorker();
        }

        private System.Threading.CancellationTokenSource? _deletionQueueCts;
        private readonly SemaphoreSlim _deletionSignal = new SemaphoreSlim(0, int.MaxValue);
        private long _lastDeletionSignalTicks = 0;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> _channelsPendingDeletion = new();

        private System.Threading.CancellationTokenSource? _migrationQueueCts;
        private readonly SemaphoreSlim _migrationSignal = new SemaphoreSlim(0, int.MaxValue);
        private long _lastMigrationSignalTicks = 0;
        private VirtualForwardProgressState? _latestChannelMigrationProgress;
        private readonly object _channelMigrationProgressLock = new();
        private volatile bool _isChannelMigrationActive = false;
        private System.Threading.CancellationTokenSource? _virtualForwardQueueCts;
        private readonly SemaphoreSlim _virtualForwardSignal = new SemaphoreSlim(0, int.MaxValue);
        private long _lastVirtualForwardSignalTicks = 0;
        private VirtualForwardProgressState? _latestVirtualForwardProgress;
        private readonly object _virtualForwardProgressLock = new();
        private readonly SemaphoreSlim _captionSignal = new SemaphoreSlim(0, int.MaxValue);
        private const int UploadCaptionYieldCooldownMs = 3000;
        private volatile bool _isCaptionYieldedToUploads = false;

        /// <summary>
        /// Помечает канал как ожидающий полного уничтожения, чтобы воркер очереди удаления не удалял его сообщения поштучно.
        /// </summary>
        public void MarkChannelPendingDeletion(long channelId)
        {
            if (channelId == 0) return;
            _channelsPendingDeletion.AddOrUpdate(channelId, 1, (_, count) => count + 1);
        }

        private bool IsChannelPendingDeletion(long channelId)
        {
            return channelId != 0 && _channelsPendingDeletion.ContainsKey(channelId);
        }

        private void ClearChannelPendingDeletion(long channelId)
        {
            if (channelId == 0) return;
            _channelsPendingDeletion.AddOrUpdate(channelId, 0, (_, count) => Math.Max(0, count - 1));
            if (_channelsPendingDeletion.TryGetValue(channelId, out int remaining) && remaining <= 0)
            {
                _channelsPendingDeletion.TryRemove(new KeyValuePair<long, int>(channelId, 0));
            }
        }

        /// <summary>
        /// Сигнализирует фоновому воркеру об отправке новых сообщений в очередь перманентного удаления
        /// </summary>
        public void TriggerDeletionQueueProcessing()
        {
            try
            {
                Volatile.Write(ref _lastDeletionSignalTicks, DateTime.UtcNow.Ticks);
                if (_deletionSignal.CurrentCount == 0)
                {
                    _deletionSignal.Release();
                }
            }
            catch { }
        }

        /// <summary>
        /// Сигнализирует фоновому воркеру о новых элементах в очереди миграции каналов
        /// </summary>
        public void TriggerChannelMigrationProcessing()
        {
            try
            {
                Volatile.Write(ref _lastMigrationSignalTicks, DateTime.UtcNow.Ticks);
                if (_migrationSignal.CurrentCount == 0)
                {
                    _migrationSignal.Release();
                }
            }
            catch { }
        }

        /// <summary>
        /// Сигнализирует фоновому воркеру о новых виртуальных копиях для пакетного форвардинга (до 100 ID за запрос).
        /// </summary>
        public void TriggerVirtualForwardProcessing()
        {
            try
            {
                Volatile.Write(ref _lastVirtualForwardSignalTicks, DateTime.UtcNow.Ticks);
                if (_virtualForwardSignal.CurrentCount == 0)
                {
                    _virtualForwardSignal.Release();
                }
            }
            catch { }
        }

        public VirtualForwardProgressState? GetCurrentVirtualForwardProgress()
        {
            lock (_virtualForwardProgressLock)
            {
                if (_latestVirtualForwardProgress != null && _latestVirtualForwardProgress.IsActive)
                {
                    return _latestVirtualForwardProgress;
                }
            }

            if (_repository != null)
            {
                try
                {
                    var (pendingCount, firstFolder) = _repository.GetPendingVirtualForwardsSummary();
                    if (pendingCount > 0)
                    {
                        var now = DateTime.UtcNow;
                        int hourlyCount = GetForwardHourlyStats(now, out _);
                        DateTime capUntil = GetForwardQuotaCapWaitUntilUtc();
                        bool isCapPause = capUntil > now;
                        return new VirtualForwardProgressState
                        {
                            IsActive = true,
                            IsCompleted = false,
                            CompletedCount = 0,
                            TotalCount = pendingCount,
                            TargetFolderName = firstFolder ?? string.Empty,
                            HourlyRequestsCount = hourlyCount,
                            HourlyLimit = ForwardHourlyRateReferenceLimit,
                            DelayMs = 0,
                            IsQuotaCapPause = isCapPause,
                            PauseUntilUtc = isCapPause ? capUntil : null
                        };
                    }
                }
                catch { }
            }

            return null;
        }

        private void NotifyVirtualForwardProgress(VirtualForwardProgressState? state)
        {
            lock (_virtualForwardProgressLock)
            {
                _latestVirtualForwardProgress = (state != null && state.IsActive) ? state : null;
            }
            OnVirtualForwardProgressChanged?.Invoke(state);
        }

        public VirtualForwardProgressState? GetCurrentChannelMigrationProgress()
        {
            lock (_channelMigrationProgressLock)
            {
                if (_latestChannelMigrationProgress != null && _latestChannelMigrationProgress.IsActive)
                {
                    return _latestChannelMigrationProgress;
                }
            }

            if (_repository != null)
            {
                try
                {
                    var (pendingCount, firstFolder) = _repository.GetPendingChannelMigrationsSummary();
                    if (pendingCount > 0)
                    {
                        var now = DateTime.UtcNow;
                        int hourlyCount = GetForwardHourlyStats(now, out _);
                        DateTime capUntil = GetForwardQuotaCapWaitUntilUtc();
                        bool isCapPause = capUntil > now;
                        return new VirtualForwardProgressState
                        {
                            OperationKind = BackgroundForwardOperationKind.ChannelMigration,
                            IsActive = true,
                            IsCompleted = false,
                            CompletedCount = 0,
                            TotalCount = pendingCount,
                            TargetFolderName = firstFolder ?? string.Empty,
                            HourlyRequestsCount = hourlyCount,
                            HourlyLimit = ForwardHourlyRateReferenceLimit,
                            DelayMs = 0,
                            IsQuotaCapPause = isCapPause,
                            PauseUntilUtc = isCapPause ? capUntil : null
                        };
                    }
                }
                catch { }
            }

            return null;
        }

        private void NotifyChannelMigrationProgress(VirtualForwardProgressState? state)
        {
            lock (_channelMigrationProgressLock)
            {
                _latestChannelMigrationProgress = (state != null && state.IsActive) ? state : null;
            }
            OnChannelMigrationProgressChanged?.Invoke(state);
        }

        /// <summary>
        /// Сигнализирует воркеру подписей о новых элементах в очереди pending_caption_updates.
        /// </summary>
        public void TriggerCaptionQueueProcessing()
        {
            try
            {
                if (_captionSignal.CurrentCount == 0)
                {
                    _captionSignal.Release();
                }
            }
            catch { }
        }

        /// <summary>
        /// Помещает отложенные обновления подписей (добавление ID сообщения после загрузки) в персистентную очередь SQLite.
        /// </summary>
        public void EnqueuePendingCaptions(int nodeId, FileUploadResult? uploadResult)
        {
            if (_repository == null || nodeId <= 0 || uploadResult?.PendingCaptions == null || uploadResult.PendingCaptions.Count == 0)
            {
                return;
            }

            bool enqueued = false;
            foreach (var item in uploadResult.PendingCaptions)
            {
                if (item.MessageId > 1 && !string.IsNullOrEmpty(item.Caption))
                {
                    _repository.EnqueueCaptionUpdate(nodeId, item.MessageId, item.Caption, item.ChannelId);
                    enqueued = true;
                }
            }

            if (enqueued)
            {
                TriggerCaptionQueueProcessing();
            }
        }

        private void StartDeletionQueueWorker()
        {
            if (_deletionQueueCts != null) return;
            _deletionQueueCts = new System.Threading.CancellationTokenSource();
            Task.Run(() => ProcessDeletionQueueAsync(_deletionQueueCts.Token));
            TriggerDeletionQueueProcessing();
        }

        private void StartChannelMigrationQueueWorker()
        {
            if (_migrationQueueCts != null) return;
            _migrationQueueCts = new System.Threading.CancellationTokenSource();
            Task.Run(() => ProcessChannelMigrationsAsync(_migrationQueueCts.Token));
            TriggerChannelMigrationProcessing();
        }

        private void StartVirtualForwardQueueWorker()
        {
            if (_virtualForwardQueueCts != null) return;
            _virtualForwardQueueCts = new System.Threading.CancellationTokenSource();
            Task.Run(() => ProcessVirtualForwardQueueAsync(_virtualForwardQueueCts.Token));
            TriggerVirtualForwardProcessing();
        }

        private async Task ProcessDeletionQueueAsync(System.Threading.CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                // 1. Ожидаем сигнала на удаление. Когда очередь пуста — поток спит без таймаутов и холостых опросов SQLite!
                try
                {
                    await _deletionSignal.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Скользящий дебаунс 2 сек (потолок 10 сек): даём Проводнику завершить пакетное удаление файлов
                // до старта поштучных RPC-удалений, чтобы при сносе всей папки в .Trash сразу удалить канал целиком
                DateTime debounceStartUtc = DateTime.UtcNow;
                while (!token.IsCancellationRequested)
                {
                    long lastTicks = Volatile.Read(ref _lastDeletionSignalTicks);
                    DateTime lastSignalUtc = lastTicks > 0 ? new DateTime(lastTicks, DateTimeKind.Utc) : debounceStartUtc;
                    double msSinceLastSignal = (DateTime.UtcNow - lastSignalUtc).TotalMilliseconds;
                    double totalWaitedMs = (DateTime.UtcNow - debounceStartUtc).TotalMilliseconds;
                    if (msSinceLastSignal >= 2000 || totalWaitedMs >= 10000)
                    {
                        break;
                    }

                    int sleepMs = (int)Math.Clamp(2000 - msSinceLastSignal, 100, 500);
                    try
                    {
                        await Task.Delay(sleepMs, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                // 2. Обрабатываем очередь до тех пор, пока она не опустеет
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await _deletionsPauseGate.WaitIfPausedAsync(token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (!IsAuthorized || _client == null || _repository == null)
                    {
                        // Не авторизованы — прерываем цикл, обработка возобновится при успешном входе
                        break;
                    }

                    // Пока MigrationQueue активно переносит пакеты, не забираем рваные куски по 20-40 ID:
                    // дожидаемся завершения очереди миграции (или её ухода на паузу FLOOD_WAIT), чтобы удалить всё пачками по 100.
                    if (_isChannelMigrationActive)
                    {
                        while (!token.IsCancellationRequested && _isChannelMigrationActive)
                        {
                            try
                            {
                                await Task.Delay(500, token);
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                        }
                        continue;
                    }

                    List<(int MessageId, long ChannelId)> batch;
                    try
                    {
                        batch = _repository.GetPendingDeletions(limit: 100);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Debug("TelegramService", $"[DeletionQueue] Ошибка чтения очереди: {ex.Message}");
                        await Task.Delay(3000, token);
                        break;
                    }

                    // Если очередь пуста — выходим из внутреннего цикла и спим глубоким сном до следующего сигнала
                    if (batch.Count == 0)
                    {
                        break;
                    }

                    AppLogger.Info("TelegramService", $"[DeletionQueue] Фоновое перманентное удаление {batch.Count} сообщений из Telegram...");

                    var channelGroups = batch.GroupBy(x => x.ChannelId).ToDictionary(g => g.Key, g => g.Select(x => x.MessageId).ToList());
                    var completedMsgIds = new List<int>();
                    bool hasRetryableFailure = false;
                    bool hasPendingChannelSkip = false;

                    bool hitFloodWait = false;
                    foreach (var kvp in channelGroups)
                    {
                        if (kvp.Key != 0L && IsChannelPendingDeletion(kvp.Key))
                        {
                            hasPendingChannelSkip = true;
                            AppLogger.Debug("TelegramService", $"[DeletionQueue] Канал ID {kvp.Key} уже ожидает полного уничтожения. Пропуск поштучного удаления {kvp.Value.Count} сообщений.");
                            continue;
                        }

                        try
                        {
                            await EnsureBackgroundFloodWaitDelayAsync(token);
                            var peer = await GetStoragePeerAsync(kvp.Key != 0L ? kvp.Key : (long?)null);
                            bool isChannel = peer is TL.InputPeerChannel;
                            const int batchSize = 100;

                            for (int i = 0; i < kvp.Value.Count; i += batchSize)
                            {
                                var count = Math.Min(batchSize, kvp.Value.Count - i);
                                var subBatch = kvp.Value.GetRange(i, count).ToArray();
                                await DeleteBatchWithBisectAsync(peer, isChannel, subBatch);
                            }

                            completedMsgIds.AddRange(kvp.Value);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
                        {
                            AppLogger.Warn("TelegramService", $"[DeletionQueue] FloodWait при удалении из канала ID {kvp.Key}: пауза {rpcEx.X} сек...");
                            hitFloodWait = true;
                            hasRetryableFailure = true;
                            break;
                        }
                        catch (Exception ex) when (kvp.Key != 0L && (ex.Message.Contains("не найден") || ex.Message.Contains("CHANNEL_INVALID") || ex.Message.Contains("CHANNEL_PRIVATE")))
                        {
                            AppLogger.Info("TelegramService", $"[DeletionQueue] Канал Telegram ID {kvp.Key} уже удален или недоступен. {kvp.Value.Count} сообщений считаются очищенными.");
                            completedMsgIds.AddRange(kvp.Value);
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Error("TelegramService", $"[DeletionQueue] Ошибка удаления из канала ID {kvp.Key}: {ex.Message}", ex);
                            hasRetryableFailure = true;
                        }
                    }

                    if (completedMsgIds.Count > 0)
                    {
                        try
                        {
                            _repository.RemovePendingDeletions(completedMsgIds);
                            AppLogger.Info("TelegramService", $"[DeletionQueue] Очищено {completedMsgIds.Count} сообщений из очереди.");
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Debug("TelegramService", $"[DeletionQueue] Ошибка удаления из базы: {ex.Message}");
                        }
                    }

                    if (hitFloodWait)
                    {
                        await EnsureBackgroundFloodWaitDelayAsync(token);
                        await Task.Delay(1000, token);
                    }
                    else if (hasRetryableFailure)
                    {
                        // При неудаче в сети/биссекции повторяем попытку через 5 секунд только пока в очереди есть записи
                        AppLogger.Warn("TelegramService", $"[DeletionQueue] Не удалось завершить пакетное удаление сообщений из Telegram. Повтор через 5 секунд...");
                        await Task.Delay(5000, token);
                    }
                    else if (hasPendingChannelSkip && completedMsgIds.Count == 0)
                    {
                        // Все записи в текущей пачке относятся к каналам, ждущим очереди _channelDeleteSemaphore
                        await Task.Delay(500, token);
                    }
                }
            }
        }

        private sealed class ForwardSlotRequest
        {
            public int OwnerIndex { get; init; }
            public int SlotKind { get; init; } // 0 = Main / Part 0, 1 = Preview, 2 = Child Part > 0
            public int PartIndex { get; init; }
            public long PartSize { get; init; }
            public int SourceMessageId { get; init; }
            public bool DropCaptions { get; init; }
            public int NewMessageId { get; set; }
            public bool PermanentError { get; set; }
            public string? ErrorMessage { get; set; }
        }

        private static bool IsTransientForwardNetworkException(Exception ex)
        {
            if (ex is TelegramNetworkException || ex is IOException || ex is SocketException || ex is TimeoutException)
            {
                return true;
            }
            if (ex.InnerException != null && IsTransientForwardNetworkException(ex.InnerException))
            {
                return true;
            }
            if (ex is TL.RpcException rpcEx)
            {
                return rpcEx.Code >= 500 ||
                       rpcEx.Message.Contains("TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
                       rpcEx.Message.Contains("RPC_CALL_FAIL", StringComparison.OrdinalIgnoreCase);
            }
            string msg = ex.Message;
            return msg.Contains("не подключен", StringComparison.OrdinalIgnoreCase) ||
                   msg.Contains("недоступна", StringComparison.OrdinalIgnoreCase) ||
                   msg.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
                   msg.Contains("socket", StringComparison.OrdinalIgnoreCase) ||
                   msg.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
                   msg.Contains("reset", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsChannelUnavailableException(Exception ex)
        {
            string msg = ex.Message;
            return msg.Contains("CHANNEL_INVALID", StringComparison.OrdinalIgnoreCase) ||
                   msg.Contains("CHANNEL_PRIVATE", StringComparison.OrdinalIgnoreCase) ||
                   msg.Contains("PEER_ID_INVALID", StringComparison.OrdinalIgnoreCase) ||
                   msg.Contains("не найден", StringComparison.OrdinalIgnoreCase);
        }

        private static List<List<ForwardSlotRequest>> BuildRpcForwardBatches(
            IReadOnlyList<List<ForwardSlotRequest>> itemSlotGroups,
            int maxSlotsPerRpc = 40)
        {
            var batches = new List<List<ForwardSlotRequest>>();
            var currentBatch = new List<ForwardSlotRequest>();
            var usedSourceMsgIds = new HashSet<int>();

            void FlushCurrentBatch()
            {
                if (currentBatch.Count > 0)
                {
                    batches.Add(currentBatch);
                    currentBatch = new List<ForwardSlotRequest>();
                    usedSourceMsgIds.Clear();
                }
            }

            foreach (var itemSlots in itemSlotGroups)
            {
                if (itemSlots.Count == 0) continue;

                bool itemDropCaptions = itemSlots[0].DropCaptions;
                bool hasInternalDuplicate = false;
                bool hasMixedDropCaptions = false;
                bool conflictsWithCurrentBatch = false;
                var itemSeen = new HashSet<int>(itemSlots.Count);
                foreach (var s in itemSlots)
                {
                    if (!itemSeen.Add(s.SourceMessageId))
                    {
                        hasInternalDuplicate = true;
                    }
                    if (s.DropCaptions != itemDropCaptions)
                    {
                        hasMixedDropCaptions = true;
                    }
                    if (usedSourceMsgIds.Contains(s.SourceMessageId))
                    {
                        conflictsWithCurrentBatch = true;
                    }
                }

                if (itemSlots.Count <= maxSlotsPerRpc && !hasInternalDuplicate && !hasMixedDropCaptions)
                {
                    bool dropCaptionsMismatch = currentBatch.Count > 0 && currentBatch[0].DropCaptions != itemDropCaptions;
                    if ((currentBatch.Count + itemSlots.Count > maxSlotsPerRpc || conflictsWithCurrentBatch || dropCaptionsMismatch) && currentBatch.Count > 0)
                    {
                        FlushCurrentBatch();
                    }
                    currentBatch.AddRange(itemSlots);
                    foreach (var s in itemSlots)
                    {
                        usedSourceMsgIds.Add(s.SourceMessageId);
                    }
                }
                else
                {
                    FlushCurrentBatch();

                    foreach (var s in itemSlots)
                    {
                        bool dropCaptionsMismatch = currentBatch.Count > 0 && currentBatch[0].DropCaptions != s.DropCaptions;
                        if ((currentBatch.Count >= maxSlotsPerRpc || usedSourceMsgIds.Contains(s.SourceMessageId) || dropCaptionsMismatch) && currentBatch.Count > 0)
                        {
                            FlushCurrentBatch();
                        }
                        currentBatch.Add(s);
                        usedSourceMsgIds.Add(s.SourceMessageId);
                    }

                    FlushCurrentBatch();
                }
            }

            FlushCurrentBatch();
            return batches;
        }

        private async Task ForwardBatchSlotsWithBisectAsync(
            TL.InputPeer sourcePeer,
            TL.InputPeer targetPeer,
            List<ForwardSlotRequest> slots,
            string statusLabel,
            bool notifyRateUi,
            bool allowHardStopFlood,
            CancellationToken cancellationToken,
            Action<DateTime?>? onPauseChanged = null)
        {
            if (slots == null || slots.Count == 0) return;

            if (slots.Count > 100)
            {
                for (int offset = 0; offset < slots.Count; offset += 100)
                {
                    int count = Math.Min(100, slots.Count - offset);
                    await ForwardBatchSlotsWithBisectAsync(
                        sourcePeer,
                        targetPeer,
                        slots.GetRange(offset, count),
                        statusLabel,
                        notifyRateUi,
                        allowHardStopFlood,
                        cancellationToken,
                        onPauseChanged);
                }
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (_client == null || !IsAuthorized)
            {
                bool reconnected = await EnsureConnectedAsync(20000, cancellationToken);
                if (!reconnected || _client == null || !IsAuthorized)
                {
                    throw new TelegramNetworkException("Сеть Telegram недоступна для пакетной пересылки.");
                }
            }

            await EnsureForwardFloodWaitDelayAsync(cancellationToken);
            await EnsureForwardPacingDelayAsync(cancellationToken, onPauseChanged);
            cancellationToken.ThrowIfCancellationRequested();

            var ids = new int[slots.Count];
            var randomIds = new long[slots.Count];
            var usedRandom = new HashSet<long>(slots.Count);
            for (int i = 0; i < slots.Count; i++)
            {
                ids[i] = slots[i].SourceMessageId;
                long rnd;
                do
                {
                    rnd = Random.Shared.NextInt64();
                } while (rnd == 0 || !usedRandom.Add(rnd));
                randomIds[i] = rnd;
            }

            var fwdFlags = TL.Methods.Messages_ForwardMessages.Flags.drop_author;
            if (slots[0].DropCaptions)
            {
                fwdFlags |= TL.Methods.Messages_ForwardMessages.Flags.drop_media_captions;
            }

            var fwdReq = new TL.Methods.Messages_ForwardMessages
            {
                from_peer = sourcePeer,
                to_peer = targetPeer,
                id = ids,
                random_id = randomIds,
                flags = fwdFlags
            };

            bool isCrossChannel = IsCrossChannelForward(sourcePeer, targetPeer);

            try
            {
                _activeForwardFileName = statusLabel;
                BeginForwardRpc(allowHardStopFlood);
                TL.UpdatesBase updates;
                bool rpcSucceeded = false;
                try
                {
                    updates = await _client.Invoke(fwdReq);
                    rpcSucceeded = true;
                }
                finally
                {
                    EndForwardRpc();
                    NotifyForwardRpcCompleted(slots.Count, rpcSucceeded);
                }

                var mapped = ExtractForwardedMessageIdsFromUpdates(updates, randomIds);
                int succeededCount = 0;
                for (int i = 0; i < slots.Count; i++)
                {
                    if (mapped[i] > 0)
                    {
                        slots[i].NewMessageId = mapped[i];
                        succeededCount++;
                    }
                    else
                    {
                        slots[i].PermanentError = true;
                        slots[i].ErrorMessage = $"Telegram не вернул новый ID для сообщения #{slots[i].SourceMessageId}";
                    }
                }

                if (isCrossChannel && succeededCount > 0)
                {
                    RecordForwardHourlyRequest(succeededCount);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                RegisterForwardFloodWait(rpcEx.X, statusLabel, statusLabel, allowHardStop: allowHardStopFlood);
                throw;
            }
            catch (Exception ex) when (IsTransientForwardNetworkException(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                if (slots.Count == 1)
                {
                    slots[0].PermanentError = true;
                    slots[0].ErrorMessage = ex.Message;
                    AppLogger.Warn("TelegramService", $"[BatchForward] Пропуск проблемного сообщения #{slots[0].SourceMessageId}: {ex.Message}");
                    return;
                }

                int mid = slots.Count / 2;
                var left = slots.GetRange(0, mid);
                var right = slots.GetRange(mid, slots.Count - mid);
                AppLogger.Warn("TelegramService", $"[BatchForward] Ошибка пакета из {slots.Count} сообщений ({ex.Message}). Биссекция на {left.Count} и {right.Count}...");
                await ForwardBatchSlotsWithBisectAsync(sourcePeer, targetPeer, left, statusLabel, notifyRateUi, allowHardStopFlood, cancellationToken, onPauseChanged);
                await ForwardBatchSlotsWithBisectAsync(sourcePeer, targetPeer, right, statusLabel, notifyRateUi, allowHardStopFlood, cancellationToken, onPauseChanged);
            }
            finally
            {
                if (string.Equals(_activeForwardFileName, statusLabel, StringComparison.Ordinal))
                {
                    _activeForwardFileName = null;
                }
            }
        }

        private static int[] ExtractForwardedMessageIdsFromUpdates(TL.UpdatesBase? updatesBase, long[] expectedRandomIds)
        {
            var result = new int[expectedRandomIds.Length];
            if (updatesBase == null || expectedRandomIds.Length == 0) return result;

            TL.Update[]? updateItems = updatesBase switch
            {
                TL.Updates u => u.updates,
                TL.UpdatesCombined uc => uc.updates,
                _ => null
            };

            if (updateItems == null || updateItems.Length == 0) return result;

            var idByRandomId = new Dictionary<long, int>(expectedRandomIds.Length);
            var orderedNewMsgIds = new List<int>(expectedRandomIds.Length);

            foreach (var update in updateItems)
            {
                if (update is TL.UpdateMessageID umid)
                {
                    if (umid.random_id != 0 && umid.id > 0)
                    {
                        idByRandomId[umid.random_id] = umid.id;
                    }
                }
                else if (update is TL.UpdateNewMessage unm && unm.message is TL.Message m && m.ID > 0)
                {
                    orderedNewMsgIds.Add(m.ID);
                }
                else if (update is TL.UpdateNewChannelMessage uncm && uncm.message is TL.Message cm && cm.ID > 0)
                {
                    orderedNewMsgIds.Add(cm.ID);
                }
            }

            int unmappedCount = 0;
            for (int i = 0; i < expectedRandomIds.Length; i++)
            {
                if (idByRandomId.TryGetValue(expectedRandomIds[i], out int mappedId) && mappedId > 0)
                {
                    result[i] = mappedId;
                }
                else
                {
                    unmappedCount++;
                }
            }

            if (unmappedCount > 0)
            {
                if (unmappedCount == expectedRandomIds.Length && orderedNewMsgIds.Count == expectedRandomIds.Length)
                {
                    for (int i = 0; i < expectedRandomIds.Length; i++)
                    {
                        result[i] = orderedNewMsgIds[i];
                    }
                }
                else
                {
                    var mappedSet = new HashSet<int>(result.Where(id => id > 0));
                    var remainingOrdered = orderedNewMsgIds.Where(id => !mappedSet.Contains(id)).ToList();
                    if (remainingOrdered.Count == unmappedCount)
                    {
                        int rIdx = 0;
                        for (int i = 0; i < result.Length; i++)
                        {
                            if (result[i] == 0)
                            {
                                result[i] = remainingOrdered[rIdx++];
                            }
                        }
                    }
                }
            }

            return result;
        }

        private async Task ProcessVirtualForwardQueueAsync(System.Threading.CancellationToken token)
        {
            try
            {
                _repository?.ResetStuckVirtualForwardsToPending();
            }
            catch { }

            int sessionCompleted = 0;
            string activeFolderName = string.Empty;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _virtualForwardSignal.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Короткий скользящий дебаунс (250 мс от последнего сигнала, потолок 800 мс),
                // чтобы Проводник успел положить пачку файлов в SQLite до первого пакетного RPC (до 100 ID)
                DateTime debounceStartUtc = DateTime.UtcNow;
                while (!token.IsCancellationRequested)
                {
                    long lastTicks = Volatile.Read(ref _lastVirtualForwardSignalTicks);
                    DateTime lastSignalUtc = lastTicks > 0 ? new DateTime(lastTicks, DateTimeKind.Utc) : debounceStartUtc;
                    double msSinceLastSignal = (DateTime.UtcNow - lastSignalUtc).TotalMilliseconds;
                    double totalWaitedMs = (DateTime.UtcNow - debounceStartUtc).TotalMilliseconds;
                    if (msSinceLastSignal >= 250 || totalWaitedMs >= 800)
                    {
                        break;
                    }

                    int sleepMs = (int)Math.Clamp(250 - msSinceLastSignal, 50, 250);
                    try
                    {
                        await Task.Delay(sleepMs, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await _virtualForwardsPauseGate.WaitIfPausedAsync(token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (!IsAuthorized || _client == null || _repository == null)
                    {
                        break;
                    }

                    List<PendingVirtualForwardItem> queueItems;
                    int totalRemainingInDb;
                    try
                    {
                        queueItems = _repository.GetPendingVirtualForwards(limit: 200);
                        totalRemainingInDb = _repository.GetPendingVirtualForwardsCount();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Debug("TelegramService", $"[VirtualForwardQueue] Ошибка чтения очереди: {ex.Message}");
                        await Task.Delay(3000, token);
                        break;
                    }

                    if (queueItems.Count == 0)
                    {
                        if (sessionCompleted > 0)
                        {
                            var finalNow = DateTime.UtcNow;
                            int finalHourly = GetForwardHourlyStats(finalNow, out _);
                            NotifyVirtualForwardProgress(new VirtualForwardProgressState
                            {
                                IsActive = false,
                                IsCompleted = true,
                                CompletedCount = sessionCompleted,
                                TotalCount = sessionCompleted,
                                TargetFolderName = activeFolderName,
                                HourlyRequestsCount = finalHourly,
                                HourlyLimit = ForwardHourlyRateReferenceLimit,
                                DelayMs = 0
                            });
                            sessionCompleted = 0;
                            activeFolderName = string.Empty;
                        }
                        else
                        {
                            NotifyVirtualForwardProgress(null);
                        }

                        TriggerCaptionQueueProcessing();
                        TriggerDeletionQueueProcessing();
                        break;
                    }

                    string? candidateFolder = queueItems.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.TargetFolderName))?.TargetFolderName;
                    if (!string.IsNullOrWhiteSpace(candidateFolder))
                    {
                        activeFolderName = candidateFolder;
                    }

                    void EmitActiveProgress(DateTime? pauseUntilUtc = null, bool isQuotaCapPause = false)
                    {
                        var nowUtc = DateTime.UtcNow;
                        int hourlyCount = GetForwardHourlyStats(nowUtc, out _);
                        int remNow = _repository?.GetPendingVirtualForwardsCount() ?? 0;
                        int totalNow = Math.Max(sessionCompleted + remNow, sessionCompleted + 1);
                        NotifyVirtualForwardProgress(new VirtualForwardProgressState
                        {
                            IsActive = true,
                            IsCompleted = false,
                            CompletedCount = sessionCompleted,
                            TotalCount = totalNow,
                            TargetFolderName = activeFolderName,
                            HourlyRequestsCount = hourlyCount,
                            HourlyLimit = ForwardHourlyRateReferenceLimit,
                            DelayMs = 0,
                            IsQuotaCapPause = isQuotaCapPause,
                            PauseUntilUtc = pauseUntilUtc
                        });
                    }

                    EmitActiveProgress();

                    await EnsureForwardFloodWaitDelayAsync(token);

                    bool hitFloodWait = false;
                    bool hitNetworkFailure = false;
                    var channelGroups = queueItems
                        .GroupBy(x => (x.SourceChannelId, x.TargetChannelId))
                        .ToList();

                    foreach (var group in channelGroups)
                    {
                        if (token.IsCancellationRequested || hitFloodWait || hitNetworkFailure) break;

                        long srcChId = group.Key.SourceChannelId;
                        long dstChId = group.Key.TargetChannelId;
                        var groupItems = group.ToList();

                        void CleanupPermanentVirtualForwardFailure(PendingVirtualForwardItem failedItem, string reason)
                        {
                            _repository.DeleteVirtualForward(failedItem.Id);
                            var targetNode = _repository.GetNodeById(failedItem.TargetNodeId);
                            if (targetNode != null &&
                                !targetNode.InTrash &&
                                !targetNode.IsDir &&
                                (targetNode.TgMessageId ?? 0) <= 0 &&
                                targetNode.InlineData == null &&
                                targetNode.Size > 0)
                            {
                                _repository.HandleLostFile(failedItem.TargetNodeId, failedItem.SourceMessageId, reason);
                                AppLogger.Warn("TelegramService", $"[VirtualForwardQueue] Задача #{failedItem.Id} (Node {failedItem.TargetNodeId}, '{targetNode.Name}') удалена из очереди, файл перенесён в .Trash: {reason}");
                            }
                            else
                            {
                                AppLogger.Warn("TelegramService", $"[VirtualForwardQueue] Задача #{failedItem.Id} (Node {failedItem.TargetNodeId}) удалена из-за постоянной ошибки исходного сообщения #{failedItem.SourceMessageId}: {reason}");
                            }
                        }

                        TL.InputPeer? sourcePeer = null;
                        TL.InputPeer? targetPeer = null;
                        try
                        {
                            sourcePeer = await GetStoragePeerAsync(srcChId != 0 ? srcChId : (long?)null);
                            targetPeer = await GetStoragePeerAsync(dstChId != 0 ? dstChId : (long?)null);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception peerEx) when (IsChannelUnavailableException(peerEx))
                        {
                            AppLogger.Warn("TelegramService", $"[VirtualForwardQueue] Канал недоступен ({srcChId} -> {dstChId}): {peerEx.Message}. Пропускаем {groupItems.Count} задач.");
                            foreach (var broken in groupItems)
                            {
                                CleanupPermanentVirtualForwardFailure(broken, $"Канал недоступен ({srcChId} -> {dstChId}): {peerEx.Message}");
                                sessionCompleted++;
                            }
                            EmitActiveProgress();
                            continue;
                        }
                        catch (Exception peerEx)
                        {
                            AppLogger.Warn("TelegramService", $"[VirtualForwardQueue] Временная ошибка получения каналов ({srcChId} -> {dstChId}): {peerEx.Message}");
                            hitNetworkFailure = true;
                            break;
                        }

                        if (sourcePeer == null || targetPeer == null)
                        {
                            AppLogger.Warn("TelegramService", $"[VirtualForwardQueue] Дескриптор канала пуст ({srcChId} -> {dstChId}). Пропуск группы из {groupItems.Count} задач.");
                            foreach (var broken in groupItems)
                            {
                                CleanupPermanentVirtualForwardFailure(broken, $"Дескриптор канала пуст ({srcChId} -> {dstChId})");
                                sessionCompleted++;
                            }
                            EmitActiveProgress();
                            continue;
                        }

                        long effectiveTargetChannelId = dstChId != 0
                            ? dstChId
                            : (targetPeer is TL.InputPeerChannel tipc ? tipc.channel_id : 0);

                        var itemSlotGroups = new List<List<ForwardSlotRequest>>(groupItems.Count);
                        for (int idx = 0; idx < groupItems.Count; idx++)
                        {
                            var vItem = groupItems[idx];
                            bool dropCaptions = !vItem.EnableCaptions;
                            var slotsForItem = new List<ForwardSlotRequest>();

                            if (vItem.IncludePreview && vItem.SourcePreviewMessageId.HasValue && vItem.SourcePreviewMessageId.Value > 0)
                            {
                                slotsForItem.Add(new ForwardSlotRequest
                                {
                                    OwnerIndex = idx,
                                    SlotKind = 1,
                                    SourceMessageId = vItem.SourcePreviewMessageId.Value,
                                    DropCaptions = dropCaptions
                                });
                            }

                            if (vItem.SourceParts != null && vItem.SourceParts.Count > 1)
                            {
                                foreach (var part in vItem.SourceParts.OrderBy(p => p.PartIndex))
                                {
                                    slotsForItem.Add(new ForwardSlotRequest
                                    {
                                        OwnerIndex = idx,
                                        SlotKind = part.PartIndex == 0 ? 0 : 2,
                                        PartIndex = part.PartIndex,
                                        PartSize = part.PartSize,
                                        SourceMessageId = part.TgMessageId,
                                        DropCaptions = dropCaptions
                                    });
                                }
                            }
                            else
                            {
                                slotsForItem.Add(new ForwardSlotRequest
                                {
                                    OwnerIndex = idx,
                                    SlotKind = 0,
                                    SourceMessageId = vItem.SourceMessageId,
                                    DropCaptions = dropCaptions
                                });
                            }

                            itemSlotGroups.Add(slotsForItem);
                        }

                        var finalizedItems = new HashSet<int>();
                        var rpcBatches = BuildRpcForwardBatches(itemSlotGroups, maxSlotsPerRpc: 40);
                        string statusLabel = string.IsNullOrWhiteSpace(activeFolderName)
                            ? $"фоновое копирование ({groupItems.Count} ф.)"
                            : $"папка «{activeFolderName}»";

                        void CommitOrCleanupProcessedItems(bool cleanupIncompleteWithNewMessages)
                        {
                            var orphanDeletions = new List<(int MessageId, long ChannelId)>();

                            for (int idx = 0; idx < groupItems.Count; idx++)
                            {
                                if (finalizedItems.Contains(idx)) continue;

                                var vItem = groupItems[idx];
                                var slots = itemSlotGroups[idx];

                                bool hasFatalPermanentError = slots.Any(s => s.SlotKind != 1 && s.PermanentError);
                                bool allRequiredResolved = slots
                                    .Where(s => s.SlotKind != 1)
                                    .All(s => s.NewMessageId > 0);
                                bool previewResolvedOrOptional = slots
                                    .Where(s => s.SlotKind == 1)
                                    .All(s => s.NewMessageId > 0 || s.PermanentError);

                                if (hasFatalPermanentError)
                                {
                                    foreach (var s in slots)
                                    {
                                        if (s.NewMessageId > 0)
                                        {
                                            orphanDeletions.Add((s.NewMessageId, effectiveTargetChannelId));
                                        }
                                    }
                                    string errReason = slots.FirstOrDefault(s => s.SlotKind != 1 && s.PermanentError)?.ErrorMessage
                                        ?? $"Постоянная ошибка фоновой пересылки исходного сообщения #{vItem.SourceMessageId}";
                                    CleanupPermanentVirtualForwardFailure(vItem, errReason);
                                    finalizedItems.Add(idx);
                                    sessionCompleted++;
                                    continue;
                                }

                                if (allRequiredResolved && previewResolvedOrOptional)
                                {
                                    var mainSlot = slots.First(s => s.SlotKind == 0);
                                    int newMsgId = mainSlot.NewMessageId;
                                    int? newPrevId = slots.FirstOrDefault(s => s.SlotKind == 1 && s.NewMessageId > 0)?.NewMessageId;
                                    if (newPrevId.HasValue && newPrevId.Value <= 0) newPrevId = null;

                                    List<Models.NodePart>? newParts = null;
                                    if (vItem.SourceParts != null && vItem.SourceParts.Count > 1)
                                    {
                                        newParts = slots
                                            .Where(s => s.SlotKind != 1)
                                            .OrderBy(s => s.PartIndex)
                                            .Select(s => new Models.NodePart(
                                                vItem.TargetNodeId,
                                                s.PartIndex,
                                                s.PartSize,
                                                s.NewMessageId,
                                                effectiveTargetChannelId))
                                            .ToList();
                                    }

                                    bool committed = _repository.CompleteVirtualForward(
                                        vItem.Id,
                                        vItem.TargetNodeId,
                                        newMsgId,
                                        newPrevId,
                                        effectiveTargetChannelId,
                                        newParts,
                                        vItem.EnableCaptions);

                                    if (!committed)
                                    {
                                        foreach (var s in slots)
                                        {
                                            if (s.NewMessageId > 0)
                                            {
                                                orphanDeletions.Add((s.NewMessageId, effectiveTargetChannelId));
                                            }
                                        }
                                        _repository.DeleteVirtualForward(vItem.Id);
                                    }

                                    finalizedItems.Add(idx);
                                    sessionCompleted++;
                                    continue;
                                }

                                if (cleanupIncompleteWithNewMessages)
                                {
                                    foreach (var s in slots)
                                    {
                                        if (s.NewMessageId > 0)
                                        {
                                            orphanDeletions.Add((s.NewMessageId, effectiveTargetChannelId));
                                            s.NewMessageId = 0;
                                        }
                                    }
                                }
                            }

                            if (orphanDeletions.Count > 0)
                            {
                                _repository.EnqueuePendingMessageDeletions(orphanDeletions);
                                TriggerDeletionQueueProcessing();
                            }

                            EmitActiveProgress();
                        }

                        bool isCrossChannel = IsCrossChannelForward(sourcePeer, targetPeer);
                        foreach (var rpcBatch in rpcBatches)
                        {
                            if (token.IsCancellationRequested) break;

                            try
                            {
                                if (isCrossChannel)
                                {
                                    await WaitForForwardQuotaCapIfNeededAsync(
                                        _virtualForwardsPauseGate,
                                        token,
                                        pauseUntilUtc => EmitActiveProgress(pauseUntilUtc, isQuotaCapPause: pauseUntilUtc.HasValue));
                                }

                                await ForwardBatchSlotsWithBisectAsync(
                                    sourcePeer,
                                    targetPeer,
                                    rpcBatch,
                                    statusLabel,
                                    notifyRateUi: false,
                                    allowHardStopFlood: false,
                                    token,
                                    pauseUntilUtc => EmitActiveProgress(pauseUntilUtc));

                                CommitOrCleanupProcessedItems(cleanupIncompleteWithNewMessages: false);
                                AppLogger.Info("TelegramService", $"[VirtualForwardQueue] Пакет ({rpcBatch.Count} сообщ. в канал {effectiveTargetChannelId}) обработан. Готово в сессии: {sessionCompleted}.");
                            }
                            catch (OperationCanceledException)
                            {
                                CommitOrCleanupProcessedItems(cleanupIncompleteWithNewMessages: true);
                                throw;
                            }
                            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
                            {
                                CommitOrCleanupProcessedItems(cleanupIncompleteWithNewMessages: true);
                                hitFloodWait = true;
                                AppLogger.Warn("TelegramService", $"[VirtualForwardQueue] FLOOD_WAIT_{rpcEx.X} ({rpcEx.X} сек). Пауза до снятия лимита...");
                                break;
                            }
                            catch (Exception ex)
                            {
                                CommitOrCleanupProcessedItems(cleanupIncompleteWithNewMessages: true);
                                hitNetworkFailure = true;
                                AppLogger.Warn("TelegramService", $"[VirtualForwardQueue] Сетевой сбой пакетной пересылки: {ex.Message}. Повтор через 5 сек...");
                                break;
                            }
                        }

                        TriggerCaptionQueueProcessing();
                        TriggerDeletionQueueProcessing();
                    }

                    if (hitFloodWait)
                    {
                        await EnsureForwardFloodWaitDelayAsync(token);
                    }
                    else if (hitNetworkFailure)
                    {
                        try
                        {
                            await Task.Delay(5000, token);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }
            }
        }

        private async Task ProcessChannelMigrationsAsync(System.Threading.CancellationToken token)
        {
            try
            {
                _repository?.ResetStuckChannelMigrationsToPending();
            }
            catch { }

            int sessionCompleted = 0;
            string activeFolderName = string.Empty;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _migrationSignal.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Короткий скользящий дебаунс (250 мс от последнего сигнала, потолок 800 мс),
                // чтобы Проводник успел положить группу перемещаемых файлов в SQLite до первого пакетного RPC
                DateTime debounceStartUtc = DateTime.UtcNow;
                while (!token.IsCancellationRequested)
                {
                    long lastTicks = Volatile.Read(ref _lastMigrationSignalTicks);
                    DateTime lastSignalUtc = lastTicks > 0 ? new DateTime(lastTicks, DateTimeKind.Utc) : debounceStartUtc;
                    double msSinceLastSignal = (DateTime.UtcNow - lastSignalUtc).TotalMilliseconds;
                    double totalWaitedMs = (DateTime.UtcNow - debounceStartUtc).TotalMilliseconds;
                    if (msSinceLastSignal >= 250 || totalWaitedMs >= 800)
                    {
                        break;
                    }

                    int sleepMs = (int)Math.Clamp(250 - msSinceLastSignal, 50, 250);
                    try
                    {
                        await Task.Delay(sleepMs, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        if (_migrationsPauseGate.IsPaused)
                        {
                            _isChannelMigrationActive = false;
                            TriggerDeletionQueueProcessing();
                            await _migrationsPauseGate.WaitIfPausedAsync(token);
                        }

                        if (!IsAuthorized || _client == null || _repository == null)
                        {
                            _isChannelMigrationActive = false;
                            break;
                        }

                        List<ChannelMigrationItem> batch;
                        try
                        {
                            batch = _repository.GetPendingChannelMigrations(limit: 100);
                        }
                        catch (Exception ex)
                        {
                            _isChannelMigrationActive = false;
                            TriggerDeletionQueueProcessing();
                            AppLogger.Debug("TelegramService", $"[MigrationQueue] Ошибка чтения очереди миграции: {ex.Message}");
                            await Task.Delay(3000, token);
                            break;
                        }

                        if (batch.Count == 0)
                        {
                            _isChannelMigrationActive = false;
                            if (sessionCompleted > 0)
                            {
                                var finalNow = DateTime.UtcNow;
                                int finalHourly = GetForwardHourlyStats(finalNow, out _);
                                NotifyChannelMigrationProgress(new VirtualForwardProgressState
                                {
                                    OperationKind = BackgroundForwardOperationKind.ChannelMigration,
                                    IsActive = false,
                                    IsCompleted = true,
                                    CompletedCount = sessionCompleted,
                                    TotalCount = sessionCompleted,
                                    TargetFolderName = activeFolderName,
                                    HourlyRequestsCount = finalHourly,
                                    HourlyLimit = ForwardHourlyRateReferenceLimit,
                                    DelayMs = 0
                                });
                                sessionCompleted = 0;
                                activeFolderName = string.Empty;
                            }
                            else
                            {
                                NotifyChannelMigrationProgress(null);
                            }

                            TriggerDeletionQueueProcessing();
                            TriggerCaptionQueueProcessing();
                            break;
                        }

                        _isChannelMigrationActive = true;
                        AppLogger.Info("TelegramService", $"[MigrationQueue] Фоновая пакетная обработка {batch.Count} файлов миграции каналов...");

                        try
                        {
                            foreach (var sampleItem in batch)
                            {
                                var sampleNode = _repository.GetNodeById(sampleItem.NodeId);
                                if (sampleNode != null && !sampleNode.InTrash)
                                {
                                    var parentNode = sampleNode.ParentId.HasValue && sampleNode.ParentId.Value > 1
                                        ? _repository.GetNodeById(sampleNode.ParentId.Value)
                                        : null;
                                    string resolvedFolder = (parentNode == null || !parentNode.ParentId.HasValue || parentNode.Name == "/")
                                        ? "Корень диска"
                                        : parentNode.Name;
                                    if (!string.IsNullOrWhiteSpace(resolvedFolder))
                                    {
                                        activeFolderName = resolvedFolder;
                                        break;
                                    }
                                }
                            }
                        }
                        catch { }

                        void EmitActiveMigrationProgress(DateTime? pauseUntilUtc = null, bool isQuotaCapPause = false)
                        {
                            var nowUtc = DateTime.UtcNow;
                            int hourlyCount = GetForwardHourlyStats(nowUtc, out _);
                            int remNow = _repository?.GetPendingChannelMigrationsCount() ?? 0;
                            int totalNow = Math.Max(sessionCompleted + remNow, sessionCompleted + 1);
                            NotifyChannelMigrationProgress(new VirtualForwardProgressState
                            {
                                OperationKind = BackgroundForwardOperationKind.ChannelMigration,
                                IsActive = true,
                                IsCompleted = false,
                                CompletedCount = sessionCompleted,
                                TotalCount = totalNow,
                                TargetFolderName = activeFolderName,
                                HourlyRequestsCount = hourlyCount,
                                HourlyLimit = ForwardHourlyRateReferenceLimit,
                                DelayMs = 0,
                                IsQuotaCapPause = isQuotaCapPause,
                                PauseUntilUtc = pauseUntilUtc
                            });
                        }

                        EmitActiveMigrationProgress();

                    bool hitFloodWait = false;
                    bool hitNetworkFailure = false;

                    var channelGroups = batch
                        .GroupBy(x => (x.SourceChannelId, x.TargetChannelId))
                        .ToList();

                    foreach (var group in channelGroups)
                    {
                        if (token.IsCancellationRequested || hitFloodWait || hitNetworkFailure) break;

                        long srcChId = group.Key.SourceChannelId;
                        long dstChId = group.Key.TargetChannelId;

                        var validEntries = new List<(ChannelMigrationItem Item, Node File, List<Models.NodePart> Parts, bool TargetPreviewEnabled, bool TargetCaptionsEnabled)>();
                        foreach (var item in group)
                        {
                            var file = _repository.GetNodeById(item.NodeId);
                            if (file == null || file.InTrash || !file.TgMessageId.HasValue || file.TgMessageId.Value <= 0)
                            {
                                _repository.DeleteChannelMigration(item.Id);
                                continue;
                            }

                            var parts = _repository.GetNodeParts(file.Id);
                            bool targetPreviewEnabled = _repository.GetEffectivePhotoPreviewEnabled(file.ParentId);
                            bool targetCaptionsEnabled = _repository.GetEffectiveCaptionsEnabled(file.ParentId);
                            validEntries.Add((item, file, parts, targetPreviewEnabled, targetCaptionsEnabled));
                        }

                        if (validEntries.Count == 0) continue;

                        TL.InputPeer? targetPeer = null;
                        TL.InputPeer? sourcePeer = null;
                        try
                        {
                            targetPeer = await GetStoragePeerAsync(dstChId);
                            sourcePeer = await GetStoragePeerAsync(srcChId);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception peerEx) when (IsChannelUnavailableException(peerEx))
                        {
                            AppLogger.Warn("TelegramService", $"[MigrationQueue] Канал недоступен ({srcChId} -> {dstChId}): {peerEx.Message}. Пропуск {validEntries.Count} элементов.");
                            foreach (var entry in validEntries)
                            {
                                _repository.DeleteChannelMigration(entry.Item.Id);
                                sessionCompleted++;
                            }
                            EmitActiveMigrationProgress();
                            continue;
                        }
                        catch (Exception peerEx)
                        {
                            AppLogger.Warn("TelegramService", $"[MigrationQueue] Ошибка получения дескрипторов каналов ({srcChId} -> {dstChId}): {peerEx.Message}. Повтор через 5 секунд...");
                            hitNetworkFailure = true;
                            break;
                        }

                        if (targetPeer == null || sourcePeer == null)
                        {
                            AppLogger.Warn("TelegramService", $"[MigrationQueue] Канал назначения ID {dstChId} или источника ID {srcChId} недоступен. Пропуск элементов.");
                            foreach (var entry in validEntries)
                            {
                                _repository.DeleteChannelMigration(entry.Item.Id);
                                sessionCompleted++;
                            }
                            EmitActiveMigrationProgress();
                            continue;
                        }

                        var itemSlotGroups = new List<List<ForwardSlotRequest>>(validEntries.Count);
                        for (int idx = 0; idx < validEntries.Count; idx++)
                        {
                            var entry = validEntries[idx];
                            bool dropCaptions = !entry.TargetCaptionsEnabled;
                            var slotsForEntry = new List<ForwardSlotRequest>();

                            if (entry.TargetPreviewEnabled && entry.File.TgPreviewMessageId.HasValue && entry.File.TgPreviewMessageId.Value > 0)
                            {
                                slotsForEntry.Add(new ForwardSlotRequest
                                {
                                    OwnerIndex = idx,
                                    SlotKind = 1,
                                    SourceMessageId = entry.File.TgPreviewMessageId.Value,
                                    DropCaptions = dropCaptions
                                });
                            }

                            if (entry.Parts != null && entry.Parts.Count > 1)
                            {
                                foreach (var part in entry.Parts.OrderBy(p => p.PartIndex))
                                {
                                    slotsForEntry.Add(new ForwardSlotRequest
                                    {
                                        OwnerIndex = idx,
                                        SlotKind = part.PartIndex == 0 ? 0 : 2,
                                        PartIndex = part.PartIndex,
                                        PartSize = part.PartSize,
                                        SourceMessageId = part.TgMessageId,
                                        DropCaptions = dropCaptions
                                    });
                                }
                            }
                            else
                            {
                                slotsForEntry.Add(new ForwardSlotRequest
                                {
                                    OwnerIndex = idx,
                                    SlotKind = 0,
                                    SourceMessageId = entry.File.TgMessageId!.Value,
                                    DropCaptions = dropCaptions
                                });
                            }

                            itemSlotGroups.Add(slotsForEntry);
                        }

                        var finalizedEntries = new HashSet<int>();
                        var rpcBatches = BuildRpcForwardBatches(itemSlotGroups, maxSlotsPerRpc: 40);

                        void CommitOrCleanupMigrations(bool cleanupIncompleteNewMessages)
                        {
                            var oldMsgsToDelete = new List<(int MessageId, long ChannelId)>();
                            var newOrphansToDelete = new List<(int MessageId, long ChannelId)>();

                            for (int idx = 0; idx < validEntries.Count; idx++)
                            {
                                if (finalizedEntries.Contains(idx)) continue;

                                var entry = validEntries[idx];
                                var slots = itemSlotGroups[idx];

                                bool hasFatalPermanentError = slots.Any(s => s.SlotKind != 1 && s.PermanentError);
                                bool allRequiredResolved = slots
                                    .Where(s => s.SlotKind != 1)
                                    .All(s => s.NewMessageId > 0);
                                bool previewResolvedOrOptional = slots
                                    .Where(s => s.SlotKind == 1)
                                    .All(s => s.NewMessageId > 0 || s.PermanentError);

                                if (hasFatalPermanentError)
                                {
                                    foreach (var s in slots)
                                    {
                                        if (s.NewMessageId > 0)
                                        {
                                            newOrphansToDelete.Add((s.NewMessageId, dstChId));
                                        }
                                    }
                                    _repository.DeleteChannelMigration(entry.Item.Id);
                                    finalizedEntries.Add(idx);
                                    sessionCompleted++;
                                    continue;
                                }

                                if (allRequiredResolved && previewResolvedOrOptional)
                                {
                                    int oldMessageId = entry.File.TgMessageId!.Value;
                                    int? oldPreviewId = entry.File.TgPreviewMessageId;

                                    var mainSlot = slots.First(s => s.SlotKind == 0);
                                    int newMsgId = mainSlot.NewMessageId;
                                    int? newPreviewId = slots.FirstOrDefault(s => s.SlotKind == 1 && s.NewMessageId > 0)?.NewMessageId;
                                    if (newPreviewId.HasValue && newPreviewId.Value <= 0) newPreviewId = null;

                                    // Старые сообщения исходного канала отправляем в очередь удаления (включая все части > 2 ГБ)
                                    oldMsgsToDelete.Add((oldMessageId, srcChId));
                                    if (oldPreviewId.HasValue && oldPreviewId.Value > 0)
                                    {
                                        oldMsgsToDelete.Add((oldPreviewId.Value, srcChId));
                                    }
                                    if (entry.Parts != null && entry.Parts.Count > 1)
                                    {
                                        foreach (var oldPart in entry.Parts.Where(p => p.PartIndex > 0 && p.TgMessageId > 0))
                                        {
                                            long pChId = oldPart.TgChannelId > 0 ? oldPart.TgChannelId : srcChId;
                                            oldMsgsToDelete.Add((oldPart.TgMessageId, pChId));
                                        }
                                    }

                                    _repository.UpdateNodeTelegramData(entry.File.Id, newMsgId, newPreviewId, dstChId);

                                    if (entry.Parts != null && entry.Parts.Count > 1)
                                    {
                                        var newParts = slots
                                            .Where(s => s.SlotKind != 1)
                                            .OrderBy(s => s.PartIndex)
                                            .Select(s => new Models.NodePart(
                                                entry.File.Id,
                                                s.PartIndex,
                                                s.PartSize,
                                                s.NewMessageId,
                                                dstChId))
                                            .ToList();
                                        _repository.SaveNodeParts(entry.File.Id, newParts);
                                    }

                                    if (entry.TargetCaptionsEnabled)
                                    {
                                        var freshMigrated = _repository.GetNodeById(entry.File.Id);
                                        if (freshMigrated != null)
                                        {
                                            _repository.EnqueueCaptionUpdatesForFiles(new List<Node> { freshMigrated });
                                        }
                                    }

                                    _repository.DeleteChannelMigration(entry.Item.Id);
                                    finalizedEntries.Add(idx);
                                    sessionCompleted++;
                                    AppLogger.Info("TelegramService", $"[MigrationQueue] Файл '{entry.File.Name}' перенесен: старый msg #{oldMessageId} -> новый msg #{newMsgId} (канал ID {dstChId}).");
                                    continue;
                                }

                                if (cleanupIncompleteNewMessages)
                                {
                                    foreach (var s in slots)
                                    {
                                        if (s.NewMessageId > 0)
                                        {
                                            newOrphansToDelete.Add((s.NewMessageId, dstChId));
                                            s.NewMessageId = 0;
                                        }
                                    }
                                }
                            }

                            if (oldMsgsToDelete.Count > 0)
                            {
                                _repository.EnqueuePendingMessageDeletions(oldMsgsToDelete);
                            }
                            if (newOrphansToDelete.Count > 0)
                            {
                                _repository.EnqueuePendingMessageDeletions(newOrphansToDelete);
                            }

                            EmitActiveMigrationProgress();
                        }

                        bool isCrossChannel = IsCrossChannelForward(sourcePeer, targetPeer);
                        foreach (var rpcBatch in rpcBatches)
                        {
                            if (token.IsCancellationRequested) break;

                            string migrationLabel = validEntries.Count == 1
                                ? validEntries[0].File.Name
                                : $"Перенос: {validEntries[0].File.Name} (+{validEntries.Count - 1} ф.)";

                            try
                            {
                                if (isCrossChannel)
                                {
                                    await WaitForForwardQuotaCapIfNeededAsync(
                                        _migrationsPauseGate,
                                        token,
                                        pauseUntilUtc =>
                                        {
                                            if (pauseUntilUtc.HasValue)
                                            {
                                                _isChannelMigrationActive = false;
                                                TriggerDeletionQueueProcessing();
                                            }
                                            else
                                            {
                                                _isChannelMigrationActive = true;
                                            }
                                            EmitActiveMigrationProgress(pauseUntilUtc, isQuotaCapPause: pauseUntilUtc.HasValue);
                                        });
                                }

                                await ForwardBatchSlotsWithBisectAsync(
                                    sourcePeer,
                                    targetPeer,
                                    rpcBatch,
                                    migrationLabel,
                                    notifyRateUi: false,
                                    allowHardStopFlood: false,
                                    token,
                                    pauseUntilUtc => EmitActiveMigrationProgress(pauseUntilUtc));

                                CommitOrCleanupMigrations(cleanupIncompleteNewMessages: false);
                            }
                            catch (OperationCanceledException)
                            {
                                CommitOrCleanupMigrations(cleanupIncompleteNewMessages: true);
                                throw;
                            }
                            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
                            {
                                CommitOrCleanupMigrations(cleanupIncompleteNewMessages: true);
                                AppLogger.Warn("TelegramService", $"[MigrationQueue] FloodWait при пакетной миграции: пауза {rpcEx.X} сек...");
                                hitFloodWait = true;
                                break;
                            }
                            catch (Exception ex)
                            {
                                CommitOrCleanupMigrations(cleanupIncompleteNewMessages: true);
                                AppLogger.Warn("TelegramService", $"[MigrationQueue] Ошибка пакетной миграции: {ex.Message}. Повтор через 5 секунд...");
                                hitNetworkFailure = true;
                                break;
                            }
                        }
                    }

                        TriggerCaptionQueueProcessing();

                        if (hitFloodWait)
                        {
                            _isChannelMigrationActive = false;
                            TriggerDeletionQueueProcessing();
                            await EnsureForwardFloodWaitDelayAsync(token);
                        }
                        else if (hitNetworkFailure)
                        {
                            _isChannelMigrationActive = false;
                            TriggerDeletionQueueProcessing();
                            try
                            {
                                await Task.Delay(5000, token);
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    _isChannelMigrationActive = false;
                }
            }
        }

        private void StartCaptionQueueWorker()
        {
            if (_queueCts != null) return;
            _queueCts = new System.Threading.CancellationTokenSource();
            Task.Run(() => ProcessCaptionQueueAsync(_queueCts.Token));
        }

        private bool IsUploadBusyForCaptionYield(DateTime nowUtc, out int waitMs)
        {
            int activePipelines = Volatile.Read(ref _activeUploadPipelineCount);
            int pendingUploads = Volatile.Read(ref _pendingUploadsCount);
            bool uploadsPausedByUser = _uploadsPauseGate.IsPaused;

            if (activePipelines > 0 || (!uploadsPausedByUser && pendingUploads > 0))
            {
                waitMs = 500;
                return true;
            }

            DateTime lastFinishedUtc;
            DateTime activeFloodUntilUtc;
            DateTime hardStopUntilUtc;
            lock (_uploadPacingLock)
            {
                lastFinishedUtc = _lastUploadActivityFinishedUtc;
                activeFloodUntilUtc = _uploadActiveFloodUntilUtc;
                hardStopUntilUtc = _uploadHardStopUntilUtc;
            }

            int remainingMs = 0;
            if (lastFinishedUtc != DateTime.MinValue)
            {
                double cooldownLeftMs = UploadCaptionYieldCooldownMs - (nowUtc - lastFinishedUtc).TotalMilliseconds;
                if (cooldownLeftMs > remainingMs)
                {
                    remainingMs = (int)Math.Ceiling(cooldownLeftMs);
                }
            }

            // При коротком FLOOD_WAIT отправки (<= 60 сек) не даём подписям сразу бить в тот же канал/лимит.
            // При длинном UploadHardStop (> 60 сек) отправки остановлены, поэтому после 3-сек охлаждения подписи могут продолжить работу.
            if (activeFloodUntilUtc > nowUtc && hardStopUntilUtc <= nowUtc)
            {
                double floodLeftMs = (activeFloodUntilUtc - nowUtc).TotalMilliseconds;
                if (floodLeftMs > remainingMs)
                {
                    remainingMs = (int)Math.Ceiling(floodLeftMs);
                }
            }

            if (remainingMs > 0)
            {
                waitMs = Math.Min(1000, Math.Max(50, remainingMs));
                return true;
            }

            waitMs = 0;
            return false;
        }

        private async Task WaitForCaptionUploadYieldAsync(CancellationToken token)
        {
            bool loggedYieldStart = false;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await _captionsPauseGate.WaitIfPausedAsync(token);

                    if (!IsUploadBusyForCaptionYield(DateTime.UtcNow, out int waitMs))
                    {
                        break;
                    }

                    _isCaptionYieldedToUploads = true;
                    if (!loggedYieldStart)
                    {
                        loggedYieldStart = true;
                        AppLogger.Info("TelegramService", $"[Caption Queue] Обнаружена активная отправка файлов: фоновое обновление подписей приостановлено до завершения отправки и {UploadCaptionYieldCooldownMs / 1000}-сек охлаждения.");
                    }

                    await Task.Delay(waitMs, token);
                }
            }
            finally
            {
                _isCaptionYieldedToUploads = false;
            }

            if (loggedYieldStart)
            {
                AppLogger.Info("TelegramService", "[Caption Queue] Отправка файлов завершена (окно охлаждения пройдено): возобновляем фоновое обновление подписей.");
            }
        }

        private async Task ProcessCaptionQueueAsync(System.Threading.CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                PendingCaptionItem? currentItem = null;
                try
                {
                    await _captionsPauseGate.WaitIfPausedAsync(token);

                    if (IsAuthorized && _client != null && _repository != null)
                    {
                        currentItem = _repository.GetNextPendingCaptionUpdate();
                        if (currentItem != null)
                        {
                            await WaitForCaptionUploadYieldAsync(token);
                            await WaitForCaptionQuotaCapIfNeededAsync(token);
                            await EnsureCaptionFloodWaitDelayAsync(token);
                            int captionTierDelayMs = await EnsureCaptionPacingDelayAsync(token);
                            if (captionTierDelayMs > _lastNotifiedCaptionTierDelayMs)
                            {
                                _lastNotifiedCaptionTierDelayMs = captionTierDelayMs;
                                var (_, decaySec, _, _, _, resetUtc) = GetWriteHourlyRateTierInfo(DateTime.UtcNow, out int writeHourCount);
                                int pendingCount = _repository.GetPendingCaptionCount();
                                OnCaptionRateTierReached?.Invoke(new CaptionRateNoticeState
                                {
                                    RequestsInLastHour = writeHourCount,
                                    HourlyLimit = HourlyRateReferenceLimit,
                                    DelayMs = captionTierDelayMs,
                                    PendingQueueCount = pendingCount,
                                    SecondsUntilWindowDecay = decaySec,
                                    WindowResetAtUtc = resetUtc
                                });
                            }
                            else if (captionTierDelayMs < _lastNotifiedCaptionTierDelayMs)
                            {
                                _lastNotifiedCaptionTierDelayMs = captionTierDelayMs;
                            }

                            // Контрольная проверка перед самым RPC: если загрузка стартовала пока мы ждали пейсинг/квоту — сразу уступаем.
                            if (IsUploadBusyForCaptionYield(DateTime.UtcNow, out _))
                            {
                                currentItem = null;
                                continue;
                            }

                            long? targetChannelId = currentItem.ChannelId ?? _repository.GetChannelIdByTgMessageId(currentItem.TgMessageId);
                            await UpdateMessageCaptionAsync(currentItem.TgMessageId, currentItem.NewCaption, targetChannelId);
                            _repository.RemovePendingCaptionUpdate(currentItem.Id);
                            currentItem = null;
                            continue;
                        }
                        else
                        {
                            _isCaptionYieldedToUploads = false;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (TL.RpcException rpcEx) when (rpcEx.Code == 420) // FLOOD_WAIT_X
                {
                    if (rpcEx.X <= 0)
                    {
                        AppLogger.Warn("TelegramService", "FloodWait при фоновом обновлении подписей (без указания секунд): пауза 5 сек...");
                        await Task.Delay(5000, token);
                    }
                    continue;
                }
                catch (TL.RpcException rpcEx) when (rpcEx.Code == 400)
                {
                    AppLogger.Warn("TelegramService", $"Неустранимая ошибка Telegram при обновлении подписи: {rpcEx.Message}. Удаление элемента из очереди.");
                    if (currentItem != null && _repository != null)
                    {
                        _repository.RemovePendingCaptionUpdate(currentItem.Id);
                    }
                    await Task.Delay(500, token);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("TelegramService", $"Ошибка обработки фоновой очереди подписей: {ex.Message}");
                    await Task.Delay(2000, token);
                }

                try
                {
                    await _captionSignal.WaitAsync(1000, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private TL.InputPeer? _storagePeer;
        private readonly SemaphoreSlim _storageLock = new SemaphoreSlim(1, 1);
        private string? _pendingChannelTitle;

        public void UpdateApiCredentials(int apiId, string apiHash, string? channelTitle = null)
        {
            bool credsChanged = true;
            if (_repository != null)
            {
                var currentAccount = _repository.GetActiveTelegramAccount();
                if (currentAccount != null && currentAccount.ApiId == apiId && currentAccount.ApiHash == apiHash)
                {
                    credsChanged = false;
                }

                var account = _repository.SaveTelegramAccount(apiId, apiHash);
                if (!string.IsNullOrWhiteSpace(channelTitle))
                {
                    string cleanTitle = channelTitle.Trim();
                    var primary = _repository.GetPrimaryTelegramChannel(account.Id);
                    if (primary != null)
                    {
                        if (!string.Equals(primary.Title, cleanTitle, StringComparison.Ordinal))
                        {
                            _repository.UpdateChannelTitle(primary.ChannelId, cleanTitle);
                            if (IsAuthorized && primary.ChannelId != 0 && !credsChanged)
                            {
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        await EditChannelTitleAsync(primary.ChannelId, cleanTitle);
                                    }
                                    catch (Exception ex)
                                    {
                                        AppLogger.Warn("TelegramService", $"Не удалось синхронизировать заголовок основного канала ID {primary.ChannelId}: {ex.Message}");
                                    }
                                });
                            }
                            else
                            {
                                _pendingChannelTitle = cleanTitle;
                            }
                        }
                    }
                    else
                    {
                        _pendingChannelTitle = cleanTitle;
                    }
                }
            }

            if (credsChanged)
            {
                _storagePeer = null;
                try { _client?.Dispose(); } catch { }
                _client = null;
                _ = ConnectAsync();
            }
        }

        public void UpdateStorageChannelTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title) || _repository == null) return;
            var account = _repository.GetActiveTelegramAccount();
            if (account == null) return;

            string cleanTitle = title.Trim();
            var primary = _repository.GetPrimaryTelegramChannel(account.Id);
            if (primary != null && !string.Equals(primary.Title, cleanTitle, StringComparison.Ordinal))
            {
                _repository.UpdateChannelTitle(primary.ChannelId, cleanTitle);
                _storagePeer = null;
                if (IsAuthorized && primary.ChannelId != 0)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await EditChannelTitleAsync(primary.ChannelId, cleanTitle);
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("TelegramService", $"Не удалось синхронизировать заголовок основного канала ID {primary.ChannelId}: {ex.Message}");
                        }
                    });
                }
                else
                {
                    _pendingChannelTitle = cleanTitle;
                }
            }
            else if (primary == null)
            {
                _pendingChannelTitle = cleanTitle;
            }
        }

        /// <summary>
        /// Сбрасывает закэшированный канал-хранилище (например, при удалении канала пользователем).
        /// </summary>
        public void InvalidateStoragePeer()
        {
            _storagePeer = null;
            _cachedPrimaryChannelExpiresUtc = DateTime.MinValue;
            _resolvedMessageChannelCache.Clear();
        }

        /// <summary>
        /// Получает или создает приватный канал-хранилище в Telegram для WebDAV файлов.
        /// Поддерживает явный выбор канала по specificChannelId.
        /// </summary>
        public async Task<TL.InputPeer> GetStoragePeerAsync(long? specificChannelId = null)
        {
            // Если передан конкретный ID канала (например, папка привязана к отдельной группе):
            if (specificChannelId.HasValue && specificChannelId.Value != 0)
            {
                var channelInfo = _repository?.GetTelegramChannel(specificChannelId.Value);
                if (channelInfo != null && channelInfo.AccessHash != 0)
                {
                    return new TL.InputPeerChannel(channelInfo.ChannelId, channelInfo.AccessHash);
                }

                if (_client != null && IsAuthorized)
                {
                    var chats = await _client.Messages_GetAllChats();
                    if (chats.chats.TryGetValue(specificChannelId.Value, out var ch) && ch is TL.Channel channel)
                    {
                        var account = _repository?.GetActiveTelegramAccount();
                        if (account != null && _repository != null)
                        {
                            _repository.SaveOrUpdateTelegramChannel(account.Id, channel.ID, channel.access_hash, channel.Title, isPrimary: false);
                        }
                        return channel.ToInputPeer();
                    }

                    throw new InvalidOperationException($"Целевой канал Telegram ID {specificChannelId.Value} не найден или недоступен.");
                }
            }

            if (_storagePeer != null)
                return _storagePeer;

            await _storageLock.WaitAsync();
            try
            {
                if (_storagePeer != null)
                    return _storagePeer;

                if (_client == null || !IsAuthorized)
                    throw new InvalidOperationException("Клиент Telegram не авторизован.");

                var account = _repository?.GetActiveTelegramAccount();
                if (account == null)
                    throw new InvalidOperationException("Аккаунт Telegram не найден в базе данных.");

                var primaryChannel = _repository?.GetPrimaryTelegramChannel(account.Id);
                string targetTitle = primaryChannel != null && !string.IsNullOrWhiteSpace(primaryChannel.Title)
                    ? primaryChannel.Title.Trim()
                    : (!string.IsNullOrWhiteSpace(_pendingChannelTitle) ? _pendingChannelTitle.Trim() : "TGramFS Storage");

                // 1. Если StorageChannelId и StorageChannelAccessHash уже сохранены в базе SQLite — мгновенно используем их без сетевых вызовов!
                if (primaryChannel != null && primaryChannel.ChannelId != 0 && primaryChannel.AccessHash != 0)
                {
                    if (!string.IsNullOrWhiteSpace(_pendingChannelTitle) &&
                        !string.Equals(primaryChannel.Title, _pendingChannelTitle, StringComparison.Ordinal))
                    {
                        string desiredTitle = _pendingChannelTitle;
                        _pendingChannelTitle = null;
                        try
                        {
                            await EditChannelTitleAsync(primaryChannel.ChannelId, desiredTitle);
                            primaryChannel.Title = desiredTitle;
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("TelegramService", $"Не удалось синхронизировать заголовок основного канала ID {primaryChannel.ChannelId}: {ex.Message}");
                        }
                    }

                    _storagePeer = new TL.InputPeerChannel(primaryChannel.ChannelId, primaryChannel.AccessHash);
                    AppLogger.Info("TelegramService", $"Подключен канал-хранилище из базы SQLite: '{primaryChannel.Title}' (ID: {primaryChannel.ChannelId}).");
                    return _storagePeer;
                }

                // 2. Если StorageChannelId есть, но хэш еще не сохранен — находим канал в диалогах
                if (primaryChannel != null && primaryChannel.ChannelId != 0)
                {
                    var chats = await _client.Messages_GetAllChats();
                    if (chats.chats.TryGetValue(primaryChannel.ChannelId, out var savedChat) &&
                        savedChat is TL.Channel sc)
                    {
                        _storagePeer = sc.ToInputPeer();
                        _repository?.SaveOrUpdateTelegramChannel(account.Id, sc.ID, sc.access_hash, sc.Title, isPrimary: true);
                        AppLogger.Info("TelegramService", $"Подключен существующий приватный канал-хранилище: {sc.Title} (ID: {sc.ID}, AccessHash сохранен в SQLite).");
                        return _storagePeer;
                    }
                    else
                    {
                        AppLogger.Warn("TelegramService", $"Канал с сохраненным ID {primaryChannel.ChannelId} не найден в диалогах пользователя. Создаем новый.");
                    }
                }

                // 3. Если ID канала нет в БД, создаем новый приватный канал
                AppLogger.Info("TelegramService", $"Основной канал-хранилище не найден. Создание нового приватного канала '{targetTitle}'...");
                var createReq = new TL.Methods.Channels_CreateChannel
                {
                    flags = TL.Methods.Channels_CreateChannel.Flags.broadcast,
                    title = targetTitle,
                    about = "Приватное облачное хранилище файлов для TGramFS Drive"
                };

                var createdUpdates = await _client.Invoke(createReq);

                if (createdUpdates is TL.Updates updates)
                {
                    foreach (var chat in updates.chats.Values)
                    {
                        if (chat is TL.Channel newCh)
                        {
                            _storagePeer = newCh.ToInputPeer();
                            _pendingChannelTitle = null;
                            _repository?.SaveOrUpdateTelegramChannel(account.Id, newCh.ID, newCh.access_hash, newCh.Title, isPrimary: true);
                            AppLogger.Info("TelegramService", $"Создан новый приватный канал '{newCh.Title}' (ID: {newCh.ID}). Записан в SQLite.");
                            await TrySetDefaultChannelPhotoAsync(newCh);
                            await TrySyncChannelToTelegramFolderInBackgroundAsync();
                            return _storagePeer;
                        }
                    }
                }

                throw new InvalidOperationException($"Не удалось создать приватный канал '{targetTitle}' в Telegram для хранения файлов.");
            }
            finally
            {
                _storageLock.Release();
            }
        }

        /// <summary>
        /// Создает новый приватный канал Telegram с названием папки и сохраняет его в SQLite.
        /// </summary>
        public async Task<TelegramChannel?> CreateCustomChannelAsync(string title)
        {
            await EnsureBackgroundFloodWaitDelayAsync();
            if (_client == null || !IsAuthorized)
                throw new InvalidOperationException("Клиент Telegram не подключен или не авторизован.");

            var account = _repository?.GetActiveTelegramAccount();
            if (account == null)
                throw new InvalidOperationException("Аккаунт Telegram не найден в базе данных.");

            string cleanTitle = title.Trim();
            AppLogger.Info("TelegramService", $"Создание нового приватного канала '{cleanTitle}'...");

            var createReq = new TL.Methods.Channels_CreateChannel
            {
                flags = TL.Methods.Channels_CreateChannel.Flags.broadcast,
                title = cleanTitle,
                about = "Приватный канал хранилища папки " + cleanTitle
            };

            BeginBackgroundRpc();
            TL.UpdatesBase createdUpdates;
            try
            {
                createdUpdates = await _client.Invoke(createReq);
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                TriggerBackgroundFloodWait(rpcEx.X, $"создание канала '{cleanTitle}'");
                throw;
            }
            finally
            {
                EndBackgroundRpc();
            }

            if (createdUpdates is TL.Updates updates)
            {
                foreach (var chat in updates.chats.Values)
                {
                    if (chat is TL.Channel newCh)
                    {
                        _repository?.SaveOrUpdateTelegramChannel(account.Id, newCh.ID, newCh.access_hash, newCh.Title, isPrimary: false);
                        AppLogger.Info("TelegramService", $"Создан новый кастомный канал '{newCh.Title}' (ID: {newCh.ID}). Записан в SQLite.");
                        await TrySetDefaultChannelPhotoAsync(newCh);
                        await TrySyncChannelToTelegramFolderInBackgroundAsync();
                        return _repository?.GetTelegramChannel(newCh.ID);
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Обновляет название канала в Telegram при переименовании привязанной папки.
        /// </summary>
        public async Task EditChannelTitleAsync(long channelId, string newTitle)
        {
            await EnsureBackgroundFloodWaitDelayAsync();
            if (_client == null || !IsAuthorized || channelId == 0) return;

            string cleanTitle = newTitle.Trim();
            try
            {
                var peer = await GetStoragePeerAsync(channelId);
                if (peer is TL.InputPeerChannel pc)
                {
                    var req = new TL.Methods.Channels_EditTitle
                    {
                        channel = new TL.InputChannel(pc.channel_id, pc.access_hash),
                        title = cleanTitle
                    };
                    BeginBackgroundRpc();
                    try
                    {
                        await _client.Invoke(req);
                    }
                    finally
                    {
                        EndBackgroundRpc();
                    }
                    _repository?.UpdateChannelTitle(channelId, cleanTitle);
                    AppLogger.Info("TelegramService", $"Название канала Telegram (ID: {channelId}) сменено на '{cleanTitle}'.");
                }
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                TriggerBackgroundFloodWait(rpcEx.X, $"переименование канала '{cleanTitle}'");
                AppLogger.Warn("TelegramService", $"Не удалось изменить название канала ID {channelId} из-за FLOOD_WAIT ({rpcEx.X} сек).");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TelegramService", $"Не удалось изменить название канала ID {channelId} в Telegram: {ex.Message}");
            }
        }

        private void EvictChannelCaches(long channelId)
        {
            if (channelId == 0) return;

            _workerPool?.CancelPendingChunksForChannel(channelId);

            foreach (var key in _documentCache.Keys)
            {
                if (key.channelId == channelId)
                {
                    _documentCache.TryRemove(key, out _);
                }
            }

            foreach (var key in _chunkMemoryCache.Keys)
            {
                if (key.channelId == channelId)
                {
                    _chunkMemoryCache.TryRemove(key, out _);
                }
            }
            _resolvedMessageChannelCache.Clear();
            _cachedPrimaryChannelExpiresUtc = DateTime.MinValue;

            foreach (var key in _networkAudits.Keys)
            {
                if (key.channelId == channelId)
                {
                    _networkAudits.TryRemove(key, out _);
                }
            }

            foreach (var key in _fileReadSequences.Keys)
            {
                if (key.channelId == channelId)
                {
                    _fileReadSequences.TryRemove(key, out _);
                }
            }

            foreach (var key in _fileDownloadLocks.Keys)
            {
                if (key.channelId == channelId)
                {
                    _fileDownloadLocks.TryRemove(key, out _);
                }
            }

            try
            {
                string cacheDir = Path.Combine(Path.GetTempPath(), "TGramFS_ReadCache");
                if (Directory.Exists(cacheDir))
                {
                    foreach (var file in Directory.EnumerateFiles(cacheDir, $"{channelId}_*.bin"))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Перманентно удаляет канал из Telegram при полном уничтожении привязанной папки.
        /// </summary>
        public async Task DeleteChannelAsync(long channelId)
        {
            if (_client == null || !IsAuthorized || channelId == 0)
            {
                ClearChannelPendingDeletion(channelId);
                return;
            }

            await _channelDeleteSemaphore.WaitAsync();
            try
            {
                await EnsureBackgroundFloodWaitDelayAsync();
                if (_client == null || !IsAuthorized) return;

                var peer = await GetStoragePeerAsync(channelId);
                if (peer is TL.InputPeerChannel pc)
                {
                    var req = new TL.Methods.Channels_DeleteChannel
                    {
                        channel = new TL.InputChannel(pc.channel_id, pc.access_hash)
                    };
                    BeginBackgroundRpc();
                    try
                    {
                        await _client.Invoke(req);
                    }
                    finally
                    {
                        EndBackgroundRpc();
                    }
                    _repository?.DeleteTelegramChannel(channelId);
                    int purged = _repository?.RemovePendingDeletionsForChannel(channelId) ?? 0;
                    EvictChannelCaches(channelId);
                    AppLogger.Info("TelegramService", purged > 0
                        ? $"Канал Telegram ID {channelId} полностью удален (очищено {purged} ожидающих сообщений из очереди)."
                        : $"Канал Telegram ID {channelId} полностью удален.");
                    await Task.Delay(350);
                }
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                TriggerBackgroundFloodWait(rpcEx.X, $"удаление канала ID {channelId}");
                AppLogger.Warn("TelegramService", $"Не удалось удалить канал ID {channelId} из-за FLOOD_WAIT ({rpcEx.X} сек).");
            }
            catch (Exception ex) when (ex.Message.Contains("CHANNEL_INVALID") || ex.Message.Contains("CHANNEL_PRIVATE") || ex.Message.Contains("не найден"))
            {
                _repository?.DeleteTelegramChannel(channelId);
                int purged = _repository?.RemovePendingDeletionsForChannel(channelId) ?? 0;
                EvictChannelCaches(channelId);
                AppLogger.Info("TelegramService", $"Канал Telegram ID {channelId} уже недоступен/удален (очищено {purged} записей очереди).");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TelegramService", $"Не удалось удалить канал ID {channelId} из Telegram: {ex.Message}");
            }
            finally
            {
                ClearChannelPendingDeletion(channelId);
                _channelDeleteSemaphore.Release();
            }
        }

        /// <summary>
        /// Мигрирует всё содержимое папки (и её подпапок) в новый канал Telegram через механизмы ForwardMessages и очистки старого канала.
        /// </summary>
        public Task MigrateSubtreeToChannelAsync(int folderNodeId, long targetChannelId, Action<string, int, int>? onProgress = null)
        {
            if (_repository == null) return Task.CompletedTask;

            // Фиксируем исходный эффективный канал до смены привязки
            long oldEffectiveChannelId = _repository.GetEffectiveChannelId(folderNodeId) ?? _repository.GetPrimaryTelegramChannel()?.ChannelId ?? 0;

            // Назначаем tg_channel_id строго для привязываемой папки.
            // Дочерние папки динамически наследуют его через GetEffectiveChannelId, а папки с собственным каналом остаются нетронутыми.
            _repository.SetFolderChannelId(folderNodeId, targetChannelId);

            // Собираем файлы для миграции, пропуская вложенные папки, у которых есть собственный уникальный tg_channel_id
            var filesToMigrate = _repository.GetFilesForChannelMigration(folderNodeId)
                .OrderBy(n => n.TgMessageId!.Value)
                .ToList();

            if (filesToMigrate.Count == 0)
            {
                AppLogger.Info("TelegramService", $"[Migration] В папке ID {folderNodeId} нет файлов для миграции.");
                return Task.CompletedTask;
            }

            AppLogger.Info("TelegramService", $"[Migration] Добавление {filesToMigrate.Count} файлов папки ID {folderNodeId} в очередь фоновой миграции в канал ID {targetChannelId}...");

            var nodeIdsBySource = filesToMigrate
                .GroupBy(f => (f.TgChannelId.HasValue && f.TgChannelId.Value != 0) ? f.TgChannelId.Value : oldEffectiveChannelId)
                .Where(g => g.Key != targetChannelId && g.Key != 0);

            foreach (var group in nodeIdsBySource)
            {
                _repository.EnqueueChannelMigrations(group.Select(f => f.Id), group.Key, targetChannelId);
            }

            TriggerChannelMigrationProcessing();
            AppLogger.Info("TelegramService", $"[Migration] Папка ID {folderNodeId} успешно привязана к каналу ID {targetChannelId}. Поставлено в очередь фоновой миграции: {filesToMigrate.Count} файлов.");
            return Task.CompletedTask;
        }

        /// <summary>
        /// Подключение к серверам Telegram и проверка наличия готовой сессии через WTelegramClient.
        /// </summary>
        public async Task ConnectAsync(bool isSilentRetry = false)
        {
            if (!isSilentRetry)
            {
                AppLogger.Info("TelegramService", "Проверка сессии и подключение к Telegram...");
                _currentSettings = _configManager.Load();
                SetPacingDelay(_currentSettings.Server.PacingDelayMs);
                AppLogger.Info("TelegramService", $"[Streaming Config] Воркеры: {_currentSettings.Server.DownloadWorkerCount} | Пейсинг: {_globalPacingDelayMs} мс | RAM Кэш: {_currentSettings.Server.MemoryCacheSizeMb} МБ (TTL: {_currentSettings.Server.ChunkMemoryCacheTtlMinutes} мин) | Старт упреждения: {_currentSettings.Server.StreamingActivationThresholdMb} МБ | Буфер аудио: {_currentSettings.Server.AudioPrefetchWindowMb} МБ | Видео: {_currentSettings.Server.StreamingPrefetchWindowMb} МБ | Прочие: {_currentSettings.Server.OtherFilesPrefetchWindowMb} МБ | Дисковый кэш: {(_currentSettings.Server.EnableDiskReadCache ? "ВКЛ" : "ВЫКЛ (100% RAM)")}");
            }
            else
            {
                _currentSettings ??= _configManager.Load();
            }
            
            var account = _repository?.GetActiveTelegramAccount();
            if (account == null || account.ApiId == 0 || string.IsNullOrWhiteSpace(account.ApiHash))
            {
                LastError = "API ID или API Hash не заданы в базе данных.";
                IsAuthorized = false;
                CurrentStep = AuthStep.NeedsPhone;
                return;
            }

            string sessionPath = account.SessionPath;
            if (!File.Exists(sessionPath))
            {
                AppLogger.Info("TelegramService", "Файл сессии не найден. Ожидается ввод номера телефона пользователем.");
                IsAuthorized = false;
                CurrentStep = AuthStep.NeedsPhone;
                LastError = null;
                try { _client?.Dispose(); } catch { }
                _client = null;
                return;
            }

            try
            {
                InitClient();
                if (_client == null) return;

                // Попытка войти по существующей сессии на диске
                string? result = await _client.Login(null);
                HandleWTelegramResult(result);
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420) // FLOOD_WAIT_X
            {
                TriggerSessionFloodWait(rpcEx.X);
                LastError = FormatFloodWaitMessage(rpcEx.X);
                AppLogger.Warn("TelegramService", $"Ошибка подключения существующей сессии: {LastError}");
                try { _client?.Dispose(); } catch { }
                _client = null;
                throw new InvalidOperationException(LastError, rpcEx);
            }
            catch (Exception ex)
            {
                if (isSilentRetry)
                {
                    AppLogger.Debug("TelegramService", $"Фоновая попытка подключения сессии к Telegram: {ex.Message}");
                }
                else
                {
                    AppLogger.Error("TelegramService", $"Ошибка подключения существующей сессии: {ex.Message}", ex);
                }
                LastError = ex.Message;
                // Сбрасываем экземпляр клиента, чтобы не оставлять его в сбойном (Faulted) состоянии
                try { _client?.Dispose(); } catch { }
                _client = null;
                throw;
            }
        }

        private void InitClient()
        {
            if (_client != null) return;

            var account = _repository?.GetActiveTelegramAccount();
            int apiId = account?.ApiId ?? 0;
            string apiHash = account?.ApiHash ?? string.Empty;
            string sessionPath = account?.SessionPath ?? "user.session";
            string? phoneNumber = account?.PhoneNumber;

            _client = new WTelegram.Client(what =>
            {
                switch (what)
                {
                    case "api_id": return apiId > 0 ? apiId.ToString() : null;
                    case "api_hash": return !string.IsNullOrEmpty(apiHash) ? apiHash : null;
                    case "session_pathname": return sessionPath;
                    case "phone_number": return phoneNumber;
                    default: return null;
                }
            });
            _client.ParallelTransfers = 2;
            _client.TcpHandler = SafeTcpHandlerAsync;
            _client.OnOther += HandleClientOtherAsync;
        }

        /// <summary>
        /// Безопасная фабрика создания TCP-подключений с контролируемым таймаутом (5 секунд).
        /// Защищает приложение от зависания на системных таймаутах Windows TCP SYN (до 75+ сек) при недоступных IPv4/IPv6 маршрутах.
        /// </summary>
        private static async Task<TcpClient> SafeTcpHandlerAsync(string host, int port)
        {
            var tcpClient = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await tcpClient.ConnectAsync(host, port, cts.Token);
                return tcpClient;
            }
            catch (OperationCanceledException)
            {
                tcpClient.Dispose();
                // Выбрасываем SocketException (TimedOut), чтобы WTelegramClient распознал таймаут сокета и перешел к следующему адресу
                throw new SocketException((int)SocketError.TimedOut);
            }
            catch
            {
                tcpClient.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Быстрый легковесный TCP-зонд к api.telegram.org:443 для проверки реального наличия интернета и доступности серверов Telegram.
        /// Динамически резолвит официальный домен через DNS (без захардкоженных IP), с таймаутом 2.5 секунды.
        /// Защищает от преждевременных попыток создания клиента WTelegram и спама ошибками HostUnreachable при согласовании Wi-Fi/DHCP.
        /// </summary>
        public static async Task<bool> CheckTelegramReachabilityAsync(int timeoutMs = 2500)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeoutMs);
                var addresses = await System.Net.Dns.GetHostAddressesAsync("api.telegram.org", cts.Token);
                if (addresses == null || addresses.Length == 0) return false;

                // Отдаем приоритет IPv4 для избежания таймаутов на немаршрутизируемых локальных IPv6-сетях
                var targetIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) 
                               ?? addresses[0];

                using var tcpClient = new TcpClient();
                await tcpClient.ConnectAsync(targetIp, 443, cts.Token);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private Task HandleClientOtherAsync(IObject arg)
        {
            if (arg is TL.ReactorError reactorErr)
            {
                AppLogger.Warn("TelegramService", $"[Reactor] Зафиксирован сбой реактора Telegram: {reactorErr.Exception?.Message}.");
                TriggerReactorReconnect("сбой реактора TL.ReactorError");
            }
            return Task.CompletedTask;
        }

        private int _isReconnecting = 0;

        /// <summary>
        /// Потокобезопасный фоновый процесс самовосстановления сессии Telegram.
        /// При отсутствии интернета выводит строго 1 предупреждение в лог, после чего тихо пингует api.telegram.org:443
        /// каждые 3 секунды без спама в лог. Как только сеть восстанавливается, запускает сессию WTelegram.
        /// </summary>
        public void TriggerReactorReconnect(string reason)
        {
            var account = _repository?.GetActiveTelegramAccount();
            if (account == null)
            {
                AppLogger.Warn("TelegramService", $"[Reactor] Запрос переподключения ({reason}) отклонен: активный аккаунт Telegram не найден в базе данных.");
                return;
            }

            // Защита от паразитного цикла: реактор должен работать ТОЛЬКО для уже успешно авторизованных сессий
            if (!IsAuthorized || CurrentStep != AuthStep.Authorized)
            {
                AppLogger.Debug("TelegramService", $"[Reactor] Запрос переподключения ({reason}) пропущен: аккаунт не находится в состоянии успешной авторизации (Статус: {CurrentStep}).");
                return;
            }

            if (Interlocked.CompareExchange(ref _isReconnecting, 1, 0) != 0)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // Если клиент формально существует и авторизован, проверяем сокет быстрым пингом с таймаутом 3 сек
                    if (_client != null && IsAuthorized)
                    {
                        try
                        {
                            var pingTask = _client.Help_GetNearestDc();
                            if (await Task.WhenAny(pingTask, Task.Delay(3000)) == pingTask)
                            {
                                await pingTask;
                                _lastSuccessfulTrafficTime = DateTime.UtcNow;
                                AppLogger.Info("TelegramService", "[Reactor] Соединение живо, реактор успешно ответил.");
                                return;
                            }
                        }
                        catch
                        {
                            // Сокет мертв, переходим к процедуре восстановления
                        }
                    }

                    if (_client != null)
                    {
                        try { _client.Dispose(); } catch { }
                        _client = null;
                    }
                    _storagePeer = null;

                    bool hasLoggedOffline = false;

                    while (true)
                    {
                        // 1. Быстрый легковесный TCP-зонд к api.telegram.org:443
                        bool isReachable = await CheckTelegramReachabilityAsync(2500);
                        if (!isReachable)
                        {
                            _isNetworkOffline = true;
                            _lastConnectionFailureTime = DateTime.UtcNow;
                            if (!hasLoggedOffline)
                            {
                                AppLogger.Warn("TelegramService", $"[Reactor] Сеть недоступна ({reason}). Ожидание подключения к интернету...");
                                hasLoggedOffline = true;
                            }

                            // Тихо ждем 3 секунды без спама в лог
                            CancellationToken waitToken;
                            lock (_reconnectWaitLock)
                            {
                                _reconnectWaitCts?.Dispose();
                                _reconnectWaitCts = new CancellationTokenSource();
                                waitToken = _reconnectWaitCts.Token;
                            }

                            try
                            {
                                await Task.Delay(3000, waitToken);
                            }
                            catch (OperationCanceledException)
                            {
                                // Системный сигнал изменения интерфейса Windows мгновенно прерывает ожидание
                            }

                            continue;
                        }

                        // 2. Интернет и Telegram доступны!
                        AppLogger.Info("TelegramService", "[Reactor] Подключение к интернету подтверждено (api.telegram.org доступен). Запуск сессии Telegram...");

                        try
                        {
                            await ConnectAsync(isSilentRetry: false);

                            if (IsAuthorized && _client != null)
                            {
                                _isNetworkOffline = false;
                                _lastSuccessfulTrafficTime = DateTime.UtcNow;
                                _lastConnectionFailureTime = DateTime.MinValue;
                                lock (_connectionLock)
                                {
                                    _connectionReadyTcs?.TrySetResult(true);
                                    _connectionReadyTcs = null;
                                }
                                TelegramWinFspFileSystem.ResetNetworkOfflineState();
                                ClearPersistedFloodStateIfExpired();
                                WakeFloodWaitDelaysOnResume();
                                AppLogger.Info("TelegramService", "[Reactor] Сессия Telegram успешно восстановлена!");
                                break;
                            }
                        }
                        catch (TL.RpcException rpcEx) when (rpcEx.Code == 420) // FLOOD_WAIT_X
                        {
                            TriggerSessionFloodWait(rpcEx.X);
                            AppLogger.Warn("TelegramService", $"[Reactor] Получен FLOOD_WAIT на {rpcEx.X} сек от серверов Telegram. Приостановка реактора на {rpcEx.X} секунд...");
                            int waitMs = Math.Max(5000, rpcEx.X * 1000);
                            await Task.Delay(waitMs);
                            continue;
                        }
                        catch (TL.RpcException rpcEx) when (rpcEx.Code == 400 && (rpcEx.Message.Contains("PHONE_NUMBER_INVALID") || rpcEx.Message.Contains("PHONE_CODE_INVALID") || rpcEx.Message.Contains("PHONE_CODE_EXPIRED") || rpcEx.Message.Contains("SESSION_REVOKED") || rpcEx.Message.Contains("AUTH_KEY_UNREGISTERED") || rpcEx.Message.Contains("USER_DEACTIVATED")))
                        {
                            AppLogger.Error("TelegramService", $"[Reactor] Фатальная ошибка авторизации: {rpcEx.Message} (Код: {rpcEx.Code}). Остановка реактора.");
                            IsAuthorized = false;
                            CurrentStep = AuthStep.NeedsPhone;
                            LastError = rpcEx.Message;
                            break;
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("TelegramService", $"[Reactor] Ошибка сессии Telegram: {ex.Message}. Повтор проверки через 3 секунды...");
                        }

                        await Task.Delay(3000);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _isReconnecting, 0);
                    lock (_connectionLock)
                    {
                        if (_client != null && IsAuthorized)
                        {
                            _connectionReadyTcs?.TrySetResult(true);
                        }
                        else
                        {
                            _connectionReadyTcs?.TrySetResult(false);
                        }
                        _connectionReadyTcs = null;
                    }
                }
            });
        }

        /// <summary>
        /// Ожидает восстановления сессии Telegram и готовности сети к передаче данных.
        /// Если клиент подключен — возвращает true мгновенно (0 задержки).
        /// При подтвержденном офлайне или отключенном адаптере возвращает false мгновенно (0 мс), не блокируя плеер при добавлении файлов.
        /// Если клиент восстанавливает соединение при доступной сети — асинхронно ожидает готовности в пределах timeoutMs.
        /// </summary>
        public async Task<bool> EnsureConnectedAsync(int timeoutMs = 20000, CancellationToken cancellationToken = default)
        {
            if (_client != null && IsAuthorized) return true;

            var account = _repository?.GetActiveTelegramAccount();
            if (account == null) return false;

            // 1. Проверяем системную доступность физической сети Windows (0 мс)
            if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
            {
                _isNetworkOffline = true;
                _lastConnectionFailureTime = DateTime.UtcNow;
                return false;
            }

            // 2. Если сервис уже зафиксировал режим офлайна — мгновенный отказ (0 мс) без подвисания плеера
            if (_isNetworkOffline)
            {
                _lastConnectionFailureTime = DateTime.UtcNow;
                return false;
            }

            // 3. Fast-fail: если последняя попытка ожидания сети завершилась неудачей менее 5 секунд назад — не висим повторно
            if ((DateTime.UtcNow - _lastConnectionFailureTime).TotalSeconds < 5)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _isReconnecting, 0, 0) == 0)
            {
                TriggerReactorReconnect("запрос операции при отключенном клиенте");
            }

            Task<bool> waitTask;
            lock (_connectionLock)
            {
                if (_client != null && IsAuthorized) return true;
                _connectionReadyTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _connectionReadyTcs.Task;
            }

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(timeoutMs);

                var completed = await Task.WhenAny(waitTask, Task.Delay(timeoutMs, cts.Token));
                if (completed == waitTask)
                {
                    bool success = await waitTask;
                    if (success)
                    {
                        _isNetworkOffline = false;
                        _lastConnectionFailureTime = DateTime.MinValue;
                        return true;
                    }
                }
            }
            catch (OperationCanceledException) { }

            _isNetworkOffline = true;
            _lastConnectionFailureTime = DateTime.UtcNow;
            return false;
        }

        private void InitWorkerPool()
        {
            if (_client == null) return;
            int configuredWorkers = Math.Clamp(_currentSettings.Server.DownloadWorkerCount > 0 ? _currentSettings.Server.DownloadWorkerCount : 1, 1, 3);
            if (_workerPool != null)
            {
                _workerPool.UpdateMainClient(_client);
                return;
            }
            _workerPool = new MtprotoDownloadWorkerPool(
                _client,
                workerCount: configuredWorkers,
                clientProvider: GetWorkerClientAsync,
                existingChunkProvider: (chId, msgId, off) => TryGetFromMemoryCache(chId, msgId, off, out var d, out _) ? d : null,
                documentRefresher: async (chId, msgId) => await GetDocumentFromMessageAsync(msgId, chId != 0 ? chId : (long?)null, forceRefresh: true)
            );
            if (_downloadsPauseGate.IsPaused)
            {
                _workerPool.Pause();
            }
        }

        /// <summary>
        /// Мгновенное применение новых настроек в рантайме без перезапуска сервиса.
        /// </summary>
        public void UpdateSettings(AppSettings settings)
        {
            _currentSettings = settings;
            SetPacingDelay(_currentSettings.Server.PacingDelayMs);
            if (_workerPool != null)
            {
                _workerPool.SetWorkerCount(_currentSettings.Server.DownloadWorkerCount);
            }
            else if (_client != null && IsAuthorized)
            {
                InitWorkerPool();
            }
            AppLogger.Info("TelegramService", $"[Config Update] Настройки сервиса обновлены: воркеров={_currentSettings.Server.DownloadWorkerCount}, пейсинг={_currentSettings.Server.PacingDelayMs} мс, RAM кэш={_currentSettings.Server.MemoryCacheSizeMb} МБ.");
        }

        /// <summary>
        /// Возвращает сессию DC основного клиента MTProto для параллельных воркеров пула.
        /// Протокол MTProto поддерживает мультиплексирование параллельных запросов чанков без повторных файловых блокировок.
        /// </summary>
        public async Task<WTelegram.Client> GetWorkerClientAsync(int workerId, int dcId)
        {
            if (_client == null || !IsAuthorized)
            {
                bool reconnected = await EnsureConnectedAsync(20000);
                if (!reconnected || _client == null)
                    throw new TelegramNetworkException("Основной клиент Telegram не инициализирован или не подключен.");
            }

            return dcId != 0 ? await _client.GetClientForDC(dcId) : _client;
        }

        private void HandleWTelegramResult(string? result)
        {
            if (result == null)
            {
                // Успешная авторизация
                IsAuthorized = true;
                CurrentStep = AuthStep.Authorized;
                LastError = null;
                _lastSuccessfulTrafficTime = DateTime.UtcNow;
                InitWorkerPool();

                if (_client?.User != null)
                {
                    var u = _client.User;
                    bool isPremium = u.flags.HasFlag(TL.User.Flags.premium);
                    CurrentUser = new TelegramUserInfo
                    {
                        Id = u.ID,
                        Username = u.MainUsername,
                        FirstName = u.first_name,
                        LastName = u.last_name,
                        Phone = u.phone,
                        IsPremium = isPremium,
                        DcId = 0
                    };

                    int targetParallelTransfers = isPremium ? 4 : 2;
                    if (_client.ParallelTransfers != targetParallelTransfers &&
                        Volatile.Read(ref _activeUploadPipelineCount) == 0 &&
                        Volatile.Read(ref _activeBackgroundRequestCount) == 0)
                    {
                        _client.ParallelTransfers = targetParallelTransfers;
                    }

                    AppLogger.Info("TelegramService", $"Успешная авторизация пользователя: {u.first_name} (ID: {u.ID}, Premium: {(isPremium ? "да" : "нет")}, ParallelTransfers: {_client.ParallelTransfers})");

                    if (!string.IsNullOrEmpty(u.phone) && _repository != null)
                    {
                        string phoneFormatted = u.phone.StartsWith("+") ? u.phone : "+" + u.phone;
                        var account = _repository.GetActiveTelegramAccount();
                        if (account != null && account.PhoneNumber != phoneFormatted)
                        {
                            _repository.UpdateAccountPhone(account.Id, phoneFormatted);
                        }
                    }

                    // Фоновый прогрев канала-хранилища и получение конфигурации DC сразу после успешной авторизации,
                    // чтобы первая операция копирования/чтения файлов выполнялась мгновенно
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (_client != null)
                            {
                                var config = await _client.Help_GetConfig();
                                if (config != null && CurrentUser != null)
                                {
                                    CurrentUser.DcId = config.this_dc;
                                }
                            }
                        }
                        catch { }

                        try
                        {
                            await GetStoragePeerAsync();
                            TriggerDeletionQueueProcessing();
                            TriggerChannelMigrationProcessing();
                            TriggerVirtualForwardProcessing();
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("TelegramService", $"Фоновый прогрев канала-хранилища: {ex.Message}");
                        }
                    });

                    OnConnectionRestored?.Invoke();
                }
            }
            else if (result == "verification_code")
            {
                IsAuthorized = false;
                CurrentStep = AuthStep.NeedsCode;
                LastError = null;
                AppLogger.Info("TelegramService", "Код подтверждения отправлен в Telegram.");
            }
            else if (result == "password")
            {
                IsAuthorized = false;
                CurrentStep = AuthStep.Needs2FA;
                LastError = null;
                AppLogger.Info("TelegramService", "Требуется ввод двухфакторного (2FA) облачного пароля.");
            }
            else
            {
                IsAuthorized = false;
                CurrentStep = AuthStep.NeedsPhone;
                LastError = $"Ожидался ввод: {result}";
            }
        }

        /// <summary>
        /// Пошаговый вход в Telegram:
        /// 1. Передаем телефон ("+3...") -> Telegram отправляет код в официальное приложение
        /// 2. Передаем код подтверждения -> если включен 2FA, требуется "password", иначе успех
        /// 3. Передаем 2FA пароль -> успех
        /// </summary>
        public async Task<string?> LoginStepAsync(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                throw new ArgumentException("Входные данные не могут быть пустыми", nameof(input));

            int remainingFlood = GetRemainingFloodWaitSeconds();
            if (remainingFlood > 0)
            {
                string floodMsg = FormatFloodWaitMessage(remainingFlood);
                LastError = floodMsg;
                throw new InvalidOperationException(floodMsg);
            }

            var account = _repository?.GetActiveTelegramAccount();
            if (account == null || account.ApiId == 0 || string.IsNullOrWhiteSpace(account.ApiHash))
            {
                LastError = "Сначала укажите и сохраните API ID и API Hash.";
                throw new InvalidOperationException(LastError);
            }

            // На первом шаге (NeedsPhone) или если клиент отсутствует/сброшен, создаем чистый экземпляр клиента
            if (CurrentStep == AuthStep.NeedsPhone || _client == null)
            {
                string phoneFormatted = input.Trim();
                if (!phoneFormatted.StartsWith("+") && char.IsDigit(phoneFormatted[0]))
                {
                    phoneFormatted = "+" + phoneFormatted;
                }
                _repository?.UpdateAccountPhone(account.Id, phoneFormatted);

                try { _client?.Dispose(); } catch { }
                _client = null;
                InitClient();
            }

            if (_client == null)
                throw new InvalidOperationException("Не удалось инициализировать Telegram Client.");

            AppLogger.Info("TelegramService", $"Отправка данных на шаге {CurrentStep} в Telegram API...");

            try
            {
                string? result = await _client.Login(input.Trim());
                HandleWTelegramResult(result);
                return result;
            }
            catch (TL.RpcException rpcEx)
            {
                AppLogger.Error("TelegramService", $"RPC Ошибка: {rpcEx.Message} (Код: {rpcEx.Code})", rpcEx);
                if (rpcEx.Code == 420) // FLOOD_WAIT_X
                {
                    TriggerSessionFloodWait(rpcEx.X);
                    LastError = FormatFloodWaitMessage(rpcEx.X);
                    throw new InvalidOperationException(LastError, rpcEx);
                }
                else if (rpcEx.Code == 400 && rpcEx.Message.Contains("PHONE_NUMBER_INVALID"))
                {
                    CurrentStep = AuthStep.NeedsPhone;
                    try { _client?.Dispose(); } catch { }
                    _client = null;
                    LastError = "Неверный формат номера телефона. Проверьте правильность и код страны (например, +3...).";
                    throw new InvalidOperationException(LastError, rpcEx);
                }
                else if (rpcEx.Code == 400 && rpcEx.Message.Contains("PHONE_CODE_INVALID"))
                {
                    LastError = "Неверный проверочный код. Проверьте цифры кода из приложения Telegram.";
                    throw new InvalidOperationException(LastError, rpcEx);
                }
                else if (rpcEx.Code == 400 && rpcEx.Message.Contains("PHONE_CODE_EXPIRED"))
                {
                    CurrentStep = AuthStep.NeedsPhone;
                    try { _client?.Dispose(); } catch { }
                    _client = null;
                    LastError = "Срок действия кода подтверждения истек. Запросите код заново.";
                    throw new InvalidOperationException(LastError, rpcEx);
                }
                else if (rpcEx.Code == 400 && rpcEx.Message.Contains("PASSWORD_HASH_INVALID"))
                {
                    LastError = "Неверный облачный пароль двухфакторной аутентификации (2FA).";
                    throw new InvalidOperationException(LastError, rpcEx);
                }

                LastError = rpcEx.Message;
                throw;
            }
            catch (Exception ex)
            {
                AppLogger.Error("TelegramService", $"Ошибка входа: {ex.Message}", ex);
                LastError = ex.Message;
                // При ошибке на шаге ввода телефона сбрасываем клиент для чистой следующей попытки
                if (CurrentStep == AuthStep.NeedsPhone)
                {
                    try { _client?.Dispose(); } catch { }
                    _client = null;
                }
                throw;
            }
        }

        /// <summary>
        /// Выход из аккаунта и удаление файла сессии.
        /// </summary>
        public void Logout()
        {
            try
            {
                _workerPool?.Dispose();
                _workerPool = null;
            }
            catch { }

            try
            {
                _client?.Dispose();
                _client = null;
            }
            catch { }

            var account = _repository?.GetActiveTelegramAccount();
            string sessionPath = account?.SessionPath ?? "user.session";

            if (File.Exists(sessionPath))
            {
                try
                {
                    File.Delete(sessionPath);
                }
                catch { }
            }
            if (account != null && _repository != null)
            {
                _repository.ClearAccountSession(account.Id);
            }

            IsAuthorized = false;
            CurrentStep = AuthStep.NeedsPhone;
            CurrentUser = null;
            _storagePeer = null;
            ResetFolderSyncState();
            AppLogger.Info("TelegramService", "Сессия сброшена.");
        }

        /// <summary>
        /// Сбрасывает процесс авторизации обратно к вводу номера телефона.
        /// Позволяет пользователю исправить опечатку в номере или начать заново при сбое.
        /// </summary>
        public void ResetAuthToPhone()
        {
            try { _client?.Dispose(); } catch { }
            _client = null;
            CurrentStep = AuthStep.NeedsPhone;
            LastError = null;
            AppLogger.Info("TelegramService", "Процесс авторизации сброшен к шагу ввода номера телефона.");
        }

        public static void BeginDownloadRpc() => Interlocked.Increment(ref _activeDownloadRequestCount);
        public static void EndDownloadRpc()
        {
            if (Interlocked.Decrement(ref _activeDownloadRequestCount) < 0)
            {
                Interlocked.Exchange(ref _activeDownloadRequestCount, 0);
            }
        }

        private static void BeginCaptionRpc() => Interlocked.Increment(ref _activeCaptionRequestCount);
        private static void EndCaptionRpc()
        {
            if (Interlocked.Decrement(ref _activeCaptionRequestCount) < 0)
            {
                Interlocked.Exchange(ref _activeCaptionRequestCount, 0);
            }
        }

        private static void BeginBackgroundRpc() => Interlocked.Increment(ref _activeBackgroundRequestCount);
        private static void EndBackgroundRpc()
        {
            if (Interlocked.Decrement(ref _activeBackgroundRequestCount) < 0)
            {
                Interlocked.Exchange(ref _activeBackgroundRequestCount, 0);
            }
        }

        private static void BeginForwardRpc(bool allowHardStop = true)
        {
            _activeForwardAllowHardStop = allowHardStop;
            Interlocked.Increment(ref _activeForwardRequestCount);
        }

        private static void EndForwardRpc()
        {
            if (Interlocked.Decrement(ref _activeForwardRequestCount) <= 0)
            {
                Interlocked.Exchange(ref _activeForwardRequestCount, 0);
                _activeForwardAllowHardStop = false;
            }
        }

        private static void BeginUploadMessageRpc() => Interlocked.Increment(ref _activeUploadMessageRpcCount);
        private static void EndUploadMessageRpc()
        {
            if (Interlocked.Decrement(ref _activeUploadMessageRpcCount) < 0)
            {
                Interlocked.Exchange(ref _activeUploadMessageRpcCount, 0);
            }
        }

        /// <summary>
        /// Возвращает оставшееся время ожидания в секундах при активном FLOOD_WAIT сессии/авторизации.
        /// </summary>
        public static int GetRemainingFloodWaitSeconds()
        {
            if (_sessionFloodWaitUntilUtc > DateTime.UtcNow)
            {
                return (int)Math.Ceiling((_sessionFloodWaitUntilUtc - DateTime.UtcNow).TotalSeconds);
            }
            return 0;
        }

        /// <summary>
        /// Форматирует человекочитаемое сообщение об ошибке FLOOD_WAIT.
        /// </summary>
        public static string FormatFloodWaitMessage(int seconds)
        {
            if (seconds >= 60)
            {
                int min = seconds / 60;
                int sec = seconds % 60;
                return $"Слишком много запросов (FLOOD_WAIT). Сервер Telegram просит подождать {min} мин {sec} сек перед повторной попыткой.";
            }
            return $"Слишком много запросов (FLOOD_WAIT). Сервер Telegram просит подождать {seconds} сек перед повторной попыткой.";
        }

        private const int FloodWaitPollSliceMs = 10000;
        private static readonly object _floodWakeLock = new();
        private static CancellationTokenSource _floodWakeCts = new();

        /// <summary>
        /// Пробуждает все активные ожидания FLOOD_WAIT после выхода Windows из сна/гибернации,
        /// чтобы они немедленно сверились с реальным временем DateTime.UtcNow.
        /// </summary>
        public static void WakeFloodWaitDelaysOnResume()
        {
            CancellationTokenSource previous;
            lock (_floodWakeLock)
            {
                previous = _floodWakeCts;
                _floodWakeCts = new CancellationTokenSource();
            }
            try { previous.Cancel(); } catch { }
        }

        private static async Task WaitUntilUtcWakeableAsync(Func<DateTime> getUntilUtc, string? logLabel, CancellationToken cancellationToken)
        {
            bool logged = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var now = DateTime.UtcNow;
                var until = getUntilUtc();
                if (until <= now) break;

                var remaining = until - now;
                if (!logged && !string.IsNullOrEmpty(logLabel))
                {
                    AppLogger.Warn("TelegramService", $"[{logLabel}] Пауза до {until.ToLocalTime():HH:mm:ss} ({remaining.TotalSeconds:F1} сек)...");
                    logged = true;
                }

                int sliceMs = (int)Math.Min(FloodWaitPollSliceMs, Math.Ceiling(remaining.TotalMilliseconds));
                if (sliceMs <= 0) break;

                CancellationToken wakeToken;
                lock (_floodWakeLock)
                {
                    wakeToken = _floodWakeCts.Token;
                }

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, wakeToken);
                try
                {
                    await Task.Delay(sliceMs, linkedCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Прервано пробуждением после сна — сразу перепроверяем DateTime.UtcNow
                }
            }

            if (logged)
            {
                _activeInstance?.ClearPersistedFloodStateIfExpired();
            }
        }

        /// <summary>
        /// Ожидание сессионного FLOOD_WAIT (авторизация, восстановление подключения, общие вызовы).
        /// Изолирован от очередей скачивания, обновления подписей и фонового удаления/миграции.
        /// </summary>
        public static Task EnsureFloodWaitDelayAsync(CancellationToken cancellationToken = default)
        {
            return WaitUntilUtcWakeableAsync(
                () => _sessionFloodWaitUntilUtc,
                "Session FLOOD_WAIT",
                cancellationToken);
        }

        /// <summary>
        /// Ожидание FLOOD_WAIT для контура скачивания и стриминга (учитывает только паузу скачивания и общую паузу сессии).
        /// </summary>
        public static Task EnsureDownloadFloodWaitDelayAsync(CancellationToken cancellationToken = default)
        {
            return WaitUntilUtcWakeableAsync(
                () => _downloadFloodWaitUntilUtc > _sessionFloodWaitUntilUtc
                    ? _downloadFloodWaitUntilUtc
                    : _sessionFloodWaitUntilUtc,
                "Download FLOOD_WAIT",
                cancellationToken);
        }

        /// <summary>
        /// Ожидание FLOOD_WAIT для изолированной фоновой очереди обновления подписей.
        /// </summary>
        public static Task EnsureCaptionFloodWaitDelayAsync(CancellationToken cancellationToken = default)
        {
            return WaitUntilUtcWakeableAsync(
                () => _captionFloodWaitUntilUtc > _sessionFloodWaitUntilUtc
                    ? _captionFloodWaitUntilUtc
                    : _sessionFloodWaitUntilUtc,
                "Caption FLOOD_WAIT",
                cancellationToken);
        }

        /// <summary>
        /// Ожидание FLOOD_WAIT для фоновых сервисных очередей (удаление, бэкапы, аватарки).
        /// </summary>
        public static Task EnsureBackgroundFloodWaitDelayAsync(CancellationToken cancellationToken = default)
        {
            return WaitUntilUtcWakeableAsync(
                () => _backgroundFloodWaitUntilUtc > _sessionFloodWaitUntilUtc
                    ? _backgroundFloodWaitUntilUtc
                    : _sessionFloodWaitUntilUtc,
                "Background FLOOD_WAIT",
                cancellationToken);
        }

        /// <summary>
        /// Ожидание FLOOD_WAIT для пересылки сообщений (Messages_ForwardMessages: миграция каналов и короткие паузы).
        /// Изолировано от фоновых очередей бэкапов/удаления.
        /// </summary>
        public static Task EnsureForwardFloodWaitDelayAsync(CancellationToken cancellationToken = default)
        {
            return WaitUntilUtcWakeableAsync(
                () => _forwardFloodWaitUntilUtc > _sessionFloodWaitUntilUtc
                    ? _forwardFloodWaitUntilUtc
                    : _sessionFloodWaitUntilUtc,
                "Forward FLOOD_WAIT",
                cancellationToken);
        }

        // Выделенный планировщик слотов времени отправки для скачивания и стриминга (Token-Bucket Pacing)
        // Гарантирует строгое квантование интервалов запуска исходящих MTProto-пакетов Upload_GetFile
        private static readonly SemaphoreSlim _globalPacingLock = new SemaphoreSlim(1, 1);
        private static DateTime _nextAllowedSendUtc = DateTime.MinValue;
        private static int _globalPacingDelayMs = ServerSettings.DefaultPacingDelayMs;

        /// <summary>
        /// Резервирует уникальный временной слот для отправки исходящего пакета Upload_GetFile.
        /// Исключает одновременную отправку пакетов разными воркерами скачивания в одну миллисекунду.
        /// </summary>
        public static async Task EnsurePacingDelayAsync(CancellationToken cancellationToken = default)
        {
            DateTime scheduledTime;
            await _globalPacingLock.WaitAsync(cancellationToken);
            try
            {
                var now = DateTime.UtcNow;
                if (_nextAllowedSendUtc < now)
                {
                    _nextAllowedSendUtc = now;
                }
                scheduledTime = _nextAllowedSendUtc;
                _nextAllowedSendUtc = _nextAllowedSendUtc.AddMilliseconds(_globalPacingDelayMs);
            }
            finally
            {
                _globalPacingLock.Release();
            }

            var waitMs = (scheduledTime - DateTime.UtcNow).TotalMilliseconds;
            if (waitMs > 0)
            {
                await Task.Delay((int)waitMs, cancellationToken);
            }
        }

        // Изолированный планировщик для фоновой очереди обновления подписей (ProcessCaptionQueueAsync).
        // Базовый интервал >= 350 мс (Math.Max(350, _globalPacingDelayMs * 2)) защищает от короткого лимита (~100 запр/30 сек),
        // а ступенчатое замедление на длинных сериях (>300 -> 750 мс, >800 -> 1400 мс, пауза 20 сек каждые 500) + реакция на FLOOD_WAIT
        // сдерживают длинное скользящее окно (~2000 редактирований). При простое >= 5 мин серия и усиление сбрасываются.
        private const int MinCaptionPacingDelayMs = 350;
        private const int CaptionTier1Threshold = 300;
        private const int CaptionTier1DelayMs = 750;
        private const int CaptionTier2Threshold = 800;
        private const int CaptionTier2DelayMs = 1400;
        private const int CaptionCooldownIntervalCount = 500;
        private const int CaptionCooldownDurationMs = 20000;
        private const int CaptionBurstIdleResetMinutes = 5;
        private const int CaptionAdaptiveMaxFloorMs = 2000;
        private static readonly SemaphoreSlim _captionPacingLock = new SemaphoreSlim(1, 1);
        private static DateTime _nextCaptionAllowedSendUtc = DateTime.MinValue;
        private static DateTime _lastCaptionSlotReservedUtc = DateTime.MinValue;
        private static DateTime _lastCaptionFloodDetectedUtc = DateTime.MinValue;
        private static int _captionBurstCount = 0;
        private static int _captionAdaptiveFloorDelayMs = 0;

        public static async Task<int> EnsureCaptionPacingDelayAsync(CancellationToken cancellationToken = default)
        {
            int globalDelayMs = Volatile.Read(ref _globalPacingDelayMs);
            int baseDelayMs = Math.Max(MinCaptionPacingDelayMs, globalDelayMs * 2);

            DateTime scheduledTime;
            int cooldownAppliedBurst = 0;
            int tierTransitionDelayMs = 0;
            int tierTransitionCount = 0;
            int hourlyPreventiveMs = 0;
            bool resetByIdle = false;

            await _captionPacingLock.WaitAsync(cancellationToken);
            try
            {
                var now = DateTime.UtcNow;
                if (_lastCaptionSlotReservedUtc != DateTime.MinValue &&
                    (now - _lastCaptionSlotReservedUtc).TotalMinutes >= CaptionBurstIdleResetMinutes &&
                    (_captionBurstCount > 0 || _captionAdaptiveFloorDelayMs > 0))
                {
                    _captionBurstCount = 0;
                    _captionAdaptiveFloorDelayMs = 0;
                    resetByIdle = true;
                }

                _captionBurstCount++;
                _lastCaptionSlotReservedUtc = now;

                int tierDelayMs = baseDelayMs;
                if (_captionBurstCount > CaptionTier2Threshold)
                {
                    tierDelayMs = Math.Max(baseDelayMs, CaptionTier2DelayMs);
                    if (_captionBurstCount == CaptionTier2Threshold + 1)
                    {
                        tierTransitionDelayMs = tierDelayMs;
                        tierTransitionCount = _captionBurstCount;
                    }
                }
                else if (_captionBurstCount > CaptionTier1Threshold)
                {
                    tierDelayMs = Math.Max(baseDelayMs, CaptionTier1DelayMs);
                    if (_captionBurstCount == CaptionTier1Threshold + 1)
                    {
                        tierTransitionDelayMs = tierDelayMs;
                        tierTransitionCount = _captionBurstCount;
                    }
                }

                int writeHourCount = GetWriteHourlyStats(now, out _, out int sendCount, out int captionCount, out _);
                hourlyPreventiveMs = ComputeHourlyPreventiveDelayMs(writeHourCount);
                _wasCaptionRateWarningActive = writeHourCount >= CaptionHourlyCapThreshold;
                int effectiveDelayMs = Math.Max(Math.Max(tierDelayMs, _captionAdaptiveFloorDelayMs), hourlyPreventiveMs);
                if (hourlyPreventiveMs > 0 && hourlyPreventiveMs != _lastLoggedCaptionPreventiveDelayMs)
                {
                    _lastLoggedCaptionPreventiveDelayMs = hourlyPreventiveMs;
                    AppLogger.Info("TelegramService", $"[Caption Pacing] Общее окно Send+Edit ({writeHourCount}/{HourlyRateReferenceLimit}, Send={sendCount}, Edit={captionCount}): активировано замедление {hourlyPreventiveMs / 1000.0:F1} сек.");
                }
                else if (hourlyPreventiveMs == 0 && _lastLoggedCaptionPreventiveDelayMs > 0)
                {
                    _lastLoggedCaptionPreventiveDelayMs = 0;
                    AppLogger.Info("TelegramService", $"[Caption Pacing] Общее окно Send+Edit сброшено ({writeHourCount}/{HourlyRateReferenceLimit}): замедление снято.");
                }

                if (_nextCaptionAllowedSendUtc < now)
                {
                    _nextCaptionAllowedSendUtc = now;
                }

                if (_captionBurstCount > 0 && _captionBurstCount % CaptionCooldownIntervalCount == 0)
                {
                    var cooldownTarget = now.AddMilliseconds(CaptionCooldownDurationMs);
                    if (cooldownTarget > _nextCaptionAllowedSendUtc)
                    {
                        _nextCaptionAllowedSendUtc = cooldownTarget;
                    }
                    cooldownAppliedBurst = _captionBurstCount;
                }

                scheduledTime = _nextCaptionAllowedSendUtc;
                _nextCaptionAllowedSendUtc = _nextCaptionAllowedSendUtc.AddMilliseconds(effectiveDelayMs);
            }
            finally
            {
                _captionPacingLock.Release();
            }

            if (resetByIdle)
            {
                AppLogger.Info("TelegramService", $"[Caption Pacing] Простой >= {CaptionBurstIdleResetMinutes} мин: серия и интервал подписей сброшены к базовому режиму ({baseDelayMs} мс).");
            }
            if (tierTransitionDelayMs > 0)
            {
                AppLogger.Info("TelegramService", $"[Caption Pacing] Серия достигла {tierTransitionCount} записей: интервал обновления подписей увеличен до {tierTransitionDelayMs} мс.");
            }
            if (cooldownAppliedBurst > 0)
            {
                AppLogger.Info("TelegramService", $"[Caption Pacing] Пройдено {cooldownAppliedBurst} записей подряд — охлаждение {CaptionCooldownDurationMs / 1000} сек...");
            }

            if (scheduledTime > DateTime.UtcNow)
            {
                await WaitUntilUtcWakeableAsync(() => scheduledTime, null, cancellationToken);
            }

            return hourlyPreventiveMs;
        }

        // Изолированный планировщик для фоновых операций (удаление, бэкапы, аватарки),
        // чтобы они не сдвигали временные слоты скачивания/стриминга (_nextAllowedSendUtc).
        private static readonly SemaphoreSlim _backgroundPacingLock = new SemaphoreSlim(1, 1);
        private static DateTime _nextBackgroundAllowedSendUtc = DateTime.MinValue;

        public static async Task EnsureBackgroundPacingDelayAsync(CancellationToken cancellationToken = default)
        {
            int effectiveDelayMs = Math.Max(ServerSettings.DefaultPacingDelayMs, Volatile.Read(ref _globalPacingDelayMs));

            DateTime scheduledTime;
            await _backgroundPacingLock.WaitAsync(cancellationToken);
            try
            {
                var now = DateTime.UtcNow;
                if (_nextBackgroundAllowedSendUtc < now)
                {
                    _nextBackgroundAllowedSendUtc = now;
                }
                scheduledTime = _nextBackgroundAllowedSendUtc;
                _nextBackgroundAllowedSendUtc = _nextBackgroundAllowedSendUtc.AddMilliseconds(effectiveDelayMs);
            }
            finally
            {
                _backgroundPacingLock.Release();
            }

            var waitMs = (scheduledTime - DateTime.UtcNow).TotalMilliseconds;
            if (waitMs > 0)
            {
                await Task.Delay((int)waitMs, cancellationToken);
            }
        }

        // Изолированный планировщик для пересылки сообщений (Messages_ForwardMessages: VirtualCopy и миграция каналов).
        private const int DefaultForwardPerMessageDelayMs = 165;
        private const int MinForwardPerMessageDelayMs = 25;
        private const int MaxForwardPerMessageDelayMs = 350;
        private static readonly SemaphoreSlim _forwardPacingLock = new SemaphoreSlim(1, 1);
        private static DateTime _nextForwardAllowedSendUtc = DateTime.MinValue;
        private static int _forwardPerMessageDelayMs = DefaultForwardPerMessageDelayMs;
        private static DateTime _lastForwardFloodDetectedForDecayUtc = DateTime.MinValue;

        public static async Task EnsureForwardPacingDelayAsync(CancellationToken cancellationToken = default, Action<DateTime?>? onPauseChanged = null)
        {
            int effectiveDelayMs = Math.Max(ServerSettings.DefaultPacingDelayMs, Volatile.Read(ref _globalPacingDelayMs));

            DateTime scheduledTime;
            await _forwardPacingLock.WaitAsync(cancellationToken);
            try
            {
                var now = DateTime.UtcNow;
                if (_nextForwardAllowedSendUtc < now)
                {
                    _nextForwardAllowedSendUtc = now;
                }
                scheduledTime = _nextForwardAllowedSendUtc;
                _nextForwardAllowedSendUtc = _nextForwardAllowedSendUtc.AddMilliseconds(effectiveDelayMs);
            }
            finally
            {
                _forwardPacingLock.Release();
            }

            var waitMs = (scheduledTime - DateTime.UtcNow).TotalMilliseconds;
            if (waitMs > 0)
            {
                int delayMs = (int)waitMs;
                bool notifiedPause = delayMs >= 3000 && onPauseChanged != null;
                if (notifiedPause)
                {
                    onPauseChanged!(scheduledTime);
                }
                try
                {
                    await Task.Delay(delayMs, cancellationToken);
                }
                finally
                {
                    if (notifiedPause)
                    {
                        onPauseChanged!(null);
                    }
                }
            }
        }

        private static void NotifyForwardRpcCompleted(int messageCount, bool succeeded)
        {
            int msgCount = Math.Max(1, messageCount);
            int baseDelayMs = Math.Max(ServerSettings.DefaultPacingDelayMs, Volatile.Read(ref _globalPacingDelayMs));
            var now = DateTime.UtcNow;

            if (succeeded &&
                (_lastForwardFloodDetectedForDecayUtc == DateTime.MinValue ||
                 (now - _lastForwardFloodDetectedForDecayUtc).TotalSeconds >= 60.0))
            {
                int current = Volatile.Read(ref _forwardPerMessageDelayMs);
                if (current > DefaultForwardPerMessageDelayMs)
                {
                    int decayed = Math.Max(DefaultForwardPerMessageDelayMs, current - 2);
                    Interlocked.CompareExchange(ref _forwardPerMessageDelayMs, decayed, current);
                }
            }

            int perMsgMs = Math.Clamp(Volatile.Read(ref _forwardPerMessageDelayMs), MinForwardPerMessageDelayMs, MaxForwardPerMessageDelayMs);
            int cooldownMs = Math.Max(baseDelayMs, msgCount * perMsgMs);
            DateTime cooldownUntil = now.AddMilliseconds(cooldownMs);

            _forwardPacingLock.Wait();
            try
            {
                if (cooldownUntil > _nextForwardAllowedSendUtc)
                {
                    _nextForwardAllowedSendUtc = cooldownUntil;
                }
            }
            finally
            {
                _forwardPacingLock.Release();
            }
        }

        /// <summary>
        /// Фиксирует завершение сетевого вызова к серверам Telegram.
        /// </summary>
        public static void NotifyRequestCompleted()
        {
        }

        public static void SetPacingDelay(int delayMs)
        {
            int effective = (delayMs >= ServerSettings.MinPacingDelayMs && delayMs <= ServerSettings.MaxPacingDelayMs)
                ? delayMs
                : ServerSettings.DefaultPacingDelayMs;
            Interlocked.Exchange(ref _globalPacingDelayMs, effective);
        }

        public static void AdaptPacingDelay(int deltaMs)
        {
            Interlocked.Exchange(ref _globalPacingDelayMs, Math.Clamp(_globalPacingDelayMs + deltaMs, ServerSettings.MinPacingDelayMs, ServerSettings.MaxPacingDelayMs));
        }

        public void TriggerFloodWait(int seconds)
        {
            TriggerSessionFloodWait(seconds);
        }

        public static void TriggerSessionFloodWait(int seconds)
        {
            if (seconds <= 0) return;
            var targetTime = DateTime.UtcNow.AddSeconds(seconds);
            if (targetTime > _sessionFloodWaitUntilUtc)
            {
                _sessionFloodWaitUntilUtc = targetTime;
            }
            AppLogger.Warn("TelegramService", $"[Session Flood] Получен FLOOD_WAIT на {seconds} сек. Пауза сессии до {_sessionFloodWaitUntilUtc.ToLocalTime():HH:mm:ss}.");
            if (_activeInstance?.IsAuthorized == true)
            {
                RecordFloodStateAndPersist(seconds, isUploadStopped: false, fileName: null, isDownload: false, scope: FloodWaitScope.General);
                NotifyFloodWaitBanner(seconds, isUploadStopped: false, fileName: null, isDownload: false, scope: FloodWaitScope.General);
            }
        }

        public static void TriggerDownloadFloodWait(int seconds, string? fileName = null)
        {
            if (seconds <= 0) seconds = 3;
            var targetTime = DateTime.UtcNow.AddSeconds(seconds);
            if (targetTime > _downloadFloodWaitUntilUtc)
            {
                _downloadFloodWaitUntilUtc = targetTime;
            }
            _globalPacingLock.Wait();
            try
            {
                if (targetTime > _nextAllowedSendUtc)
                {
                    _nextAllowedSendUtc = targetTime;
                }
            }
            finally
            {
                _globalPacingLock.Release();
            }
            AdaptPacingDelay(20);
            int dlChunks = GetDownloadHourlyStats(DateTime.UtcNow, out DateTime? dlResetUtc);
            string dlResetText = dlResetUtc.HasValue ? $", сброс в {dlResetUtc.Value.ToLocalTime():HH:mm:ss}" : string.Empty;
            AppLogger.Warn("TelegramService", $"[Download Flood] Получен FLOOD_WAIT на {seconds} сек при скачивании. Пауза скачивания до {_downloadFloodWaitUntilUtc.ToLocalTime():HH:mm:ss}. Пейсинг скачивания адаптирован до {_globalPacingDelayMs} мс. Счётчик Download (без лимита): {dlChunks} чанков{dlResetText}.");
            if (_activeInstance?.IsAuthorized == true)
            {
                RecordFloodStateAndPersist(seconds, isUploadStopped: false, fileName: fileName, isDownload: true, scope: FloodWaitScope.Download);
                NotifyFloodWaitBanner(seconds, isUploadStopped: false, fileName: fileName, isDownload: true, scope: FloodWaitScope.Download);
            }
        }

        public static void TriggerCaptionFloodWait(int seconds, string? source = null)
        {
            if (seconds <= 0) return;
            var now = DateTime.UtcNow;
            var targetTime = now.AddSeconds(seconds);
            if (targetTime > _captionFloodWaitUntilUtc)
            {
                _captionFloodWaitUntilUtc = targetTime;
            }

            int updatedFloorDelay = 0;
            _captionPacingLock.Wait();
            try
            {
                if (targetTime > _nextCaptionAllowedSendUtc)
                {
                    _nextCaptionAllowedSendUtc = targetTime;
                }
                if ((now - _lastCaptionFloodDetectedUtc).TotalMilliseconds >= 1500)
                {
                    _lastCaptionFloodDetectedUtc = now;
                    _captionAdaptiveFloorDelayMs = _captionAdaptiveFloorDelayMs == 0
                        ? CaptionTier1DelayMs
                        : Math.Min(CaptionAdaptiveMaxFloorMs, _captionAdaptiveFloorDelayMs * 2);
                    updatedFloorDelay = _captionAdaptiveFloorDelayMs;
                }
            }
            finally
            {
                _captionPacingLock.Release();
            }

            string srcTag = string.IsNullOrWhiteSpace(source) ? string.Empty : $" ({source})";
            string floorTag = updatedFloorDelay > 0 ? $" Минимальный интервал подписей повышен до {updatedFloorDelay} мс." : string.Empty;
            AppLogger.Warn("TelegramService", $"[Caption Flood] Получен FLOOD_WAIT на {seconds} сек{srcTag}. Очередь обновления подписей приостановлена до {_captionFloodWaitUntilUtc.ToLocalTime():HH:mm:ss} (скачивание и загрузка не затронуты).{floorTag}");
            if (_activeInstance?.IsAuthorized == true)
            {
                const string captionBannerTitle = "Фоновое обновление подписей";
                RecordFloodStateAndPersist(seconds, isUploadStopped: false, fileName: captionBannerTitle, isDownload: false, scope: FloodWaitScope.Caption);
                NotifyFloodWaitBanner(seconds, isUploadStopped: false, fileName: captionBannerTitle, isDownload: false, scope: FloodWaitScope.Caption);
            }
        }

        public static void TriggerBackgroundFloodWait(int seconds, string? source = null)
        {
            if (seconds <= 0) return;
            var targetTime = DateTime.UtcNow.AddSeconds(seconds);
            if (targetTime > _backgroundFloodWaitUntilUtc)
            {
                _backgroundFloodWaitUntilUtc = targetTime;
            }
            _backgroundPacingLock.Wait();
            try
            {
                if (targetTime > _nextBackgroundAllowedSendUtc)
                {
                    _nextBackgroundAllowedSendUtc = targetTime;
                }
            }
            finally
            {
                _backgroundPacingLock.Release();
            }

            string bannerName = string.IsNullOrWhiteSpace(source) ? "Фоновые операции Telegram" : source;
            AppLogger.Warn("TelegramService", $"[Background Flood] Получен FLOOD_WAIT на {seconds} сек ({bannerName}). Фоновая очередь приостановлена до {_backgroundFloodWaitUntilUtc.ToLocalTime():HH:mm:ss} (скачивание не затронуто).");
            if (_activeInstance?.IsAuthorized == true)
            {
                RecordFloodStateAndPersist(seconds, isUploadStopped: false, fileName: bannerName, isDownload: false, scope: FloodWaitScope.Background);
                NotifyFloodWaitBanner(seconds, isUploadStopped: false, fileName: bannerName, isDownload: false, scope: FloodWaitScope.Background);
            }
        }

        // Изолированный адаптивный пейсинг исходящих сообщений при загрузке файлов в Telegram.
        // Базовый пост-RPC интервал между завершением предыдущего SendMessageAsync и стартом следующего — 275 мс (для мелких файлов без холодного старта; крупные файлы >= 275 мс идут с 0 мс ожидания).
        // Адаптивная добавка стартует с 0 мс; при первом FLOOD_WAIT выставляется 180 мс, затем 200 мс, далее +50 мс за каждый новый эпизод (потолок 2000 мс).
        // При FLOOD_WAIT > 60 сек выставляется жёсткая блокировка новых отправок (_uploadHardStopUntilUtc) до истечения таймера Telegram.
        // Откат: -25 мс через 90 сек чистой работы; при касании границы интервал удваивается (90 -> 180 -> 300 сек).
        // При простое >= 5 мин между отправками задержка и интервал сбрасываются к 0 мс / 90 сек.
        private static readonly Regex FloodWaitLogRegex = new(@"FLOOD_(?:PREMIUM_)?WAIT_(\d+)", RegexOptions.Compiled);
        private static bool IsPremiumFloodException(TL.RpcException? rpcEx) =>
            rpcEx != null && rpcEx.Message.Contains("FLOOD_PREMIUM_WAIT", StringComparison.Ordinal);
        private static readonly object _uploadPacingLock = new();
        private static int _uploadPacingDelayMs = 0;
        private static int _uploadCleanSendsSinceLastChange = 0;
        private static int _uploadDecayIntervalSeconds = UploadPacingBaseDecayIntervalSeconds;
        private static DateTime _lastUploadFloodDetectedUtc = DateTime.MinValue;
        private static DateTime _lastUploadChunkFloodLoggedUtc = DateTime.MinValue;
        private static DateTime _lastUploadChunkFloodUntilUtc = DateTime.MinValue;
        private static DateTime _lastDownloadChunkFloodLoggedUtc = DateTime.MinValue;
        private static DateTime _lastDownloadChunkFloodUntilUtc = DateTime.MinValue;
        private static DateTime _uploadActiveFloodUntilUtc = DateTime.MinValue;
        private static DateTime _uploadHardStopUntilUtc = DateTime.MinValue;
        private static DateTime _lastForwardFloodDetectedUtc = DateTime.MinValue;
        private static DateTime _forwardHardStopUntilUtc = DateTime.MinValue;
        private static DateTime _uploadLastPacingChangeUtc = DateTime.MinValue;
        private static DateTime _uploadLastDecayAttemptUtc = DateTime.MinValue;
        private static DateTime _lastUploadActivityFinishedUtc = DateTime.MinValue;
        private static DateTime _lastUploadSendMessageCompletedUtc = DateTime.MinValue;
        private static readonly Dictionary<FloodWaitScope, DateTime> _lastFloodBannerNotifyByScopeUtc = new();
        private const int UploadBaselinePostRpcIntervalMs = 275;
        private const int UploadPacingInitialFloodDelayMs = 180;
        private const int UploadPacingSecondFloodDelayMs = 200;
        private const int UploadPacingStepMs = 50;
        private const int UploadPacingMaxDelayMs = 2000;
        private const int UploadPacingDecayStepMs = 25;
        private const int UploadPacingBaseDecayIntervalSeconds = 90;
        private const int UploadPacingMaxDecayIntervalSeconds = 300;
        private const int UploadPacingIdleResetMinutes = 5;
        private const int UploadFloodDedupWindowMs = 1500;
        private const int UploadHardStopThresholdSeconds = 60;
        private const int FloodPersistThresholdSeconds = 10;
        private const string FloodStateFileName = "flood_state.json";
        private static string FloodStateFilePath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FloodStateFileName);
        private static readonly object _floodStateFileLock = new();
        private static readonly Dictionary<FloodWaitScope, ActiveFloodBannerState> _activeFloodBanners = new();

        // Фиксированные часовые окна Telegram (T0 + 1 час + 20 сек запаса):
        // 1) Общее окно SendMessage + EditMessage (лимит ~2000/ч): подписи ставятся на паузу с 1600,
        //    отправка мягко замедляется на 3 с в диапазоне 1851..1919 и ждёт сброса при >= 1920,
        //    автобэкапы тихо откладываются при >= 1995 и разрешены во время паузы потолка при запасе >= 60 сек.
        // 2) Изолированное окно межканальной пересылки Messages_ForwardMessages (лимит ~2000/ч):
        //    внутриканальное копирование не учитывается, при >= 1920 очередь пересылки/миграции ждёт сброса окна.
        // Состояние окон хранится в rate_state.json.
        private const int FixedHourlyWindowMinutes = 60;
        private const int FixedHourlyWindowSafetySeconds = 20;
        private const int FixedHourlyWindowTotalSeconds = (FixedHourlyWindowMinutes * 60) + FixedHourlyWindowSafetySeconds;
        private const int HourlyRateReferenceLimit = 2000;
        private const int CaptionHourlyCapThreshold = 1600;
        private const int UploadHourlySlowdownStartThreshold = 1850;
        private const int UploadHourlySlowdownDelayMs = 3000;
        private const int UploadHourlyCapThreshold = 1920;
        private const int BackupHourlyCapThreshold = 1995;
        private const int BackupQuotaCapResetMarginSeconds = 60;
        private const int ForwardHourlyRateReferenceLimit = 2000;
        private const int ForwardHourlyCapThreshold = 1920;
        private const int FloodSyncThresholdSeconds = 120;
        private const int DownloadRatePersistBatchSize = 100;
        private const string RateStateFileName = "rate_state.json";
        private static string RateStateFilePath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, RateStateFileName);
        private static readonly object _rateStateFileLock = new();
        private static readonly FixedHourlyRateWindow _writeFixedWindow = new(FixedHourlyWindowTotalSeconds);
        private static readonly FixedHourlyRateWindow _forwardFixedWindow = new(FixedHourlyWindowTotalSeconds);
        private static readonly FixedHourlyRateWindow _deleteFixedWindow = new(FixedHourlyWindowTotalSeconds);
        private static readonly FixedHourlyRateWindow _downloadFixedWindow = new(FixedHourlyWindowTotalSeconds);
        private static DateTime _lastRateStatePersistUtc = DateTime.MinValue;
        private static int _unsavedRateEventsCount = 0;
        private static int _unsavedDownloadRateEventsCount = 0;
        private static int _lastLoggedUploadPreventiveDelayMs = 0;
        private static int _lastLoggedCaptionPreventiveDelayMs = 0;
        private static int _lastNotifiedCaptionTierDelayMs = 0;
        private static DateTime _lastLoggedUploadCapResetUtc = DateTime.MinValue;
        private static DateTime _lastLoggedCaptionCapResetUtc = DateTime.MinValue;
        private static DateTime _lastLoggedForwardCapResetUtc = DateTime.MinValue;
        private static bool _wasUploadRateWarningActive = false;
        private static bool _wasCaptionRateWarningActive = false;
        private static int _writeCapWaitCount = 0;
        private static int _forwardCapWaitCount = 0;
        private static UploadRateLimitState? _activeWriteCapWaitState;
        private static UploadRateLimitState? _activeForwardCapWaitState;

        private sealed class FixedHourlyRateWindow
        {
            private readonly object _lock = new();
            private readonly TimeSpan _window;
            private DateTime? _windowStartUtc;
            private DateTime? _forcedResetAtUtc;
            private int _primaryCount;
            private int _secondaryCount;

            public FixedHourlyRateWindow(int windowSeconds)
            {
                _window = TimeSpan.FromSeconds(Math.Max(60, windowSeconds));
            }

            private DateTime? GetEffectiveResetUtcLocked()
            {
                if (_forcedResetAtUtc.HasValue)
                {
                    return _forcedResetAtUtc.Value;
                }
                if (_windowStartUtc.HasValue)
                {
                    return _windowStartUtc.Value.Add(_window);
                }
                return null;
            }

            private bool PruneIfExpiredLocked(DateTime nowUtc)
            {
                DateTime? resetAt = GetEffectiveResetUtcLocked();
                if (resetAt.HasValue && nowUtc >= resetAt.Value)
                {
                    _windowStartUtc = null;
                    _forcedResetAtUtc = null;
                    _primaryCount = 0;
                    _secondaryCount = 0;
                    return true;
                }
                return false;
            }

            public int GetStats(DateTime nowUtc, out int primaryCount, out int secondaryCount, out DateTime? resetAtUtc)
            {
                lock (_lock)
                {
                    PruneIfExpiredLocked(nowUtc);
                    primaryCount = _primaryCount;
                    secondaryCount = _secondaryCount;
                    resetAtUtc = GetEffectiveResetUtcLocked();
                    return _primaryCount + _secondaryCount;
                }
            }

            public int Record(DateTime nowUtc, int primaryDelta, int secondaryDelta)
            {
                int pDelta = Math.Max(0, primaryDelta);
                int sDelta = Math.Max(0, secondaryDelta);
                lock (_lock)
                {
                    PruneIfExpiredLocked(nowUtc);
                    if (pDelta == 0 && sDelta == 0)
                    {
                        return _primaryCount + _secondaryCount;
                    }

                    if (!_windowStartUtc.HasValue && !_forcedResetAtUtc.HasValue)
                    {
                        _windowStartUtc = nowUtc;
                    }

                    _primaryCount += pDelta;
                    _secondaryCount += sDelta;
                    return _primaryCount + _secondaryCount;
                }
            }

            public void SyncWithServerFloodWait(DateTime nowUtc, int waitSeconds)
            {
                if (waitSeconds <= 0) return;

                lock (_lock)
                {
                    PruneIfExpiredLocked(nowUtc);
                    DateTime candidateReset = nowUtc.AddSeconds(waitSeconds + 5);
                    if (!_forcedResetAtUtc.HasValue || candidateReset > _forcedResetAtUtc.Value)
                    {
                        _forcedResetAtUtc = candidateReset;
                    }
                    if (!_windowStartUtc.HasValue)
                    {
                        _windowStartUtc = _forcedResetAtUtc.Value.Subtract(_window);
                    }
                }
            }

            public (DateTime? WindowStartUtc, DateTime? ForcedResetAtUtc, int PrimaryCount, int SecondaryCount) ExportState(DateTime nowUtc)
            {
                lock (_lock)
                {
                    PruneIfExpiredLocked(nowUtc);
                    return (_windowStartUtc, _forcedResetAtUtc, _primaryCount, _secondaryCount);
                }
            }

            public int LoadFixed(DateTime? windowStartUtc, DateTime? forcedResetAtUtc, int primaryCount, int secondaryCount, DateTime nowUtc)
            {
                lock (_lock)
                {
                    _windowStartUtc = NormalizeUtc(windowStartUtc);
                    _forcedResetAtUtc = NormalizeUtc(forcedResetAtUtc);
                    _primaryCount = Math.Max(0, primaryCount);
                    _secondaryCount = Math.Max(0, secondaryCount);

                    if (_windowStartUtc.HasValue && _windowStartUtc.Value > nowUtc.AddMinutes(1))
                    {
                        _windowStartUtc = nowUtc;
                    }

                    PruneIfExpiredLocked(nowUtc);
                    if (!_windowStartUtc.HasValue && !_forcedResetAtUtc.HasValue)
                    {
                        _primaryCount = 0;
                        _secondaryCount = 0;
                    }
                    else if (_primaryCount == 0 && _secondaryCount == 0 && !_forcedResetAtUtc.HasValue)
                    {
                        _windowStartUtc = null;
                    }

                    return _primaryCount + _secondaryCount;
                }
            }

            public int MigrateFromLegacyTimestamps(IEnumerable<DateTime>? primaryTimestamps, IEnumerable<DateTime>? secondaryTimestamps, DateTime nowUtc)
            {
                lock (_lock)
                {
                    DateTime cutoff = nowUtc.Subtract(_window);
                    DateTime futureAllowance = nowUtc.AddMinutes(1);
                    DateTime? earliest = null;
                    int pCount = 0;
                    int sCount = 0;

                    if (primaryTimestamps != null)
                    {
                        foreach (var raw in primaryTimestamps)
                        {
                            DateTime utc = NormalizeUtc(raw)!.Value;
                            if (utc > cutoff && utc <= futureAllowance)
                            {
                                pCount++;
                                if (!earliest.HasValue || utc < earliest.Value) earliest = utc;
                            }
                        }
                    }

                    if (secondaryTimestamps != null)
                    {
                        foreach (var raw in secondaryTimestamps)
                        {
                            DateTime utc = NormalizeUtc(raw)!.Value;
                            if (utc > cutoff && utc <= futureAllowance)
                            {
                                sCount++;
                                if (!earliest.HasValue || utc < earliest.Value) earliest = utc;
                            }
                        }
                    }

                    _windowStartUtc = earliest;
                    _forcedResetAtUtc = null;
                    _primaryCount = pCount;
                    _secondaryCount = sCount;
                    return _primaryCount + _secondaryCount;
                }
            }

            private static DateTime? NormalizeUtc(DateTime? dt)
            {
                if (!dt.HasValue || dt.Value == DateTime.MinValue) return null;
                return dt.Value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc)
                    : dt.Value.ToUniversalTime();
            }
        }

        private sealed class PersistedRateStateFile
        {
            public DateTime? WriteWindowStartUtc { get; set; }
            public DateTime? WriteForcedResetAtUtc { get; set; }
            public int SendCount { get; set; }
            public int CaptionCount { get; set; }

            public DateTime? ForwardWindowStartUtc { get; set; }
            public DateTime? ForwardForcedResetAtUtc { get; set; }
            public int ForwardCount { get; set; }

            public DateTime? DeleteWindowStartUtc { get; set; }
            public int DeleteRpcCount { get; set; }
            public int DeleteMessageCount { get; set; }

            public DateTime? DownloadWindowStartUtc { get; set; }
            public int DownloadChunkCount { get; set; }

            // Устаревшие поля для однократной миграции старого формата rate_state.json
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public List<DateTime>? SendTimestampsUtc { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public List<DateTime>? CaptionTimestampsUtc { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public List<DateTime>? ForwardTimestampsUtc { get; set; }
        }

        private static bool IsCrossChannelForward(TL.InputPeer? sourcePeer, TL.InputPeer? targetPeer)
        {
            if (sourcePeer is TL.InputPeerChannel srcCh && targetPeer is TL.InputPeerChannel dstCh)
            {
                return srcCh.channel_id != dstCh.channel_id;
            }
            if (sourcePeer is TL.InputPeerSelf && targetPeer is TL.InputPeerSelf)
            {
                return false;
            }
            if (sourcePeer is TL.InputPeerChat srcChat && targetPeer is TL.InputPeerChat dstChat)
            {
                return srcChat.chat_id != dstChat.chat_id;
            }
            return true;
        }

        private static int GetWriteHourlyStats(DateTime nowUtc, out int? secondsUntilReset, out int sendCount, out int captionCount, out DateTime? resetAtUtc)
        {
            int total = _writeFixedWindow.GetStats(nowUtc, out sendCount, out captionCount, out resetAtUtc);
            secondsUntilReset = resetAtUtc.HasValue && resetAtUtc.Value > nowUtc
                ? Math.Max(1, (int)Math.Ceiling((resetAtUtc.Value - nowUtc).TotalSeconds))
                : null;
            return total;
        }

        private static int GetForwardHourlyStats(DateTime nowUtc, out DateTime? resetAtUtc)
        {
            return _forwardFixedWindow.GetStats(nowUtc, out _, out _, out resetAtUtc);
        }

        private static void GetDeleteHourlyStats(DateTime nowUtc, out int rpcCount, out int messageCount, out DateTime? resetAtUtc)
        {
            _deleteFixedWindow.GetStats(nowUtc, out rpcCount, out messageCount, out resetAtUtc);
        }

        private static int GetDownloadHourlyStats(DateTime nowUtc, out DateTime? resetAtUtc)
        {
            return _downloadFixedWindow.GetStats(nowUtc, out _, out _, out resetAtUtc);
        }

        private static int ComputeHourlyPreventiveDelayMs(int requestsInHour)
        {
            if (requestsInHour <= UploadHourlySlowdownStartThreshold) return 0;
            return UploadHourlySlowdownDelayMs;
        }

        private static (int DelayMs, int? DecaySeconds, int? NextDelayMs, int SendCount, int CaptionCount, DateTime? ResetAtUtc) GetWriteHourlyRateTierInfo(
            DateTime nowUtc,
            out int countInHour)
        {
            countInHour = GetWriteHourlyStats(nowUtc, out int? resetSec, out int sendCount, out int captionCount, out DateTime? resetAtUtc);
            int currentDelay = ComputeHourlyPreventiveDelayMs(countInHour);
            int? nextDelay = currentDelay > 0 ? 0 : null;
            return (currentDelay, resetSec, nextDelay, sendCount, captionCount, resetAtUtc);
        }

        private static (int DelayMs, int? DecaySeconds, int? NextDelayMs, DateTime? ResetAtUtc) GetForwardHourlyRateTierInfo(
            DateTime nowUtc,
            out int countInHour)
        {
            countInHour = GetForwardHourlyStats(nowUtc, out DateTime? resetAtUtc);
            int? resetSec = resetAtUtc.HasValue && resetAtUtc.Value > nowUtc
                ? Math.Max(1, (int)Math.Ceiling((resetAtUtc.Value - nowUtc).TotalSeconds))
                : null;
            return (0, resetSec, null, resetAtUtc);
        }

        private static DateTime GetWriteQuotaCapWaitUntilUtc(int threshold)
        {
            var now = DateTime.UtcNow;
            int count = GetWriteHourlyStats(now, out _, out _, out _, out DateTime? resetAtUtc);
            if (count >= threshold && resetAtUtc.HasValue && resetAtUtc.Value > now)
            {
                return resetAtUtc.Value;
            }
            return DateTime.MinValue;
        }

        private static DateTime GetForwardQuotaCapWaitUntilUtc()
        {
            var now = DateTime.UtcNow;
            int count = GetForwardHourlyStats(now, out DateTime? resetAtUtc);
            if (count >= ForwardHourlyCapThreshold && resetAtUtc.HasValue && resetAtUtc.Value > now)
            {
                return resetAtUtc.Value;
            }
            return DateTime.MinValue;
        }

        private static void LoadPersistedRateState()
        {
            lock (_rateStateFileLock)
            {
                string path = RateStateFilePath;
                if (!File.Exists(path)) return;

                try
                {
                    string json = File.ReadAllText(path);
                    var model = JsonSerializer.Deserialize<PersistedRateStateFile>(json);
                    if (model == null)
                    {
                        DeletePersistedRateStateNoLock();
                        return;
                    }

                    var now = DateTime.UtcNow;
                    int writeCount;
                    int forwardCount;
                    int deleteRpcCount = 0;
                    int deleteMsgCount = 0;
                    int downloadChunkCount = 0;
                    bool hasNewFormat = model.WriteWindowStartUtc.HasValue || model.WriteForcedResetAtUtc.HasValue ||
                                        model.ForwardWindowStartUtc.HasValue || model.ForwardForcedResetAtUtc.HasValue ||
                                        model.DeleteWindowStartUtc.HasValue ||
                                        model.DownloadWindowStartUtc.HasValue;

                    if (hasNewFormat)
                    {
                        writeCount = _writeFixedWindow.LoadFixed(model.WriteWindowStartUtc, model.WriteForcedResetAtUtc, model.SendCount, model.CaptionCount, now);
                        forwardCount = _forwardFixedWindow.LoadFixed(model.ForwardWindowStartUtc, model.ForwardForcedResetAtUtc, model.ForwardCount, 0, now);
                        _deleteFixedWindow.LoadFixed(model.DeleteWindowStartUtc, null, model.DeleteRpcCount, model.DeleteMessageCount, now);
                        GetDeleteHourlyStats(now, out deleteRpcCount, out deleteMsgCount, out _);
                        downloadChunkCount = _downloadFixedWindow.LoadFixed(model.DownloadWindowStartUtc, null, model.DownloadChunkCount, 0, now);
                    }
                    else
                    {
                        writeCount = _writeFixedWindow.MigrateFromLegacyTimestamps(model.SendTimestampsUtc, model.CaptionTimestampsUtc, now);
                        forwardCount = _forwardFixedWindow.MigrateFromLegacyTimestamps(model.ForwardTimestampsUtc, null, now);
                    }

                    if (writeCount == 0 && forwardCount == 0 && deleteRpcCount == 0 && deleteMsgCount == 0 && downloadChunkCount == 0)
                    {
                        DeletePersistedRateStateNoLock();
                        return;
                    }

                    GetWriteHourlyStats(now, out _, out int sendCount, out int captionCount, out DateTime? writeReset);
                    GetForwardHourlyStats(now, out DateTime? fwdReset);
                    GetDeleteHourlyStats(now, out deleteRpcCount, out deleteMsgCount, out DateTime? delReset);
                    downloadChunkCount = GetDownloadHourlyStats(now, out DateTime? dlReset);
                    string writeResetText = writeReset.HasValue ? $", сброс в {writeReset.Value.ToLocalTime():HH:mm:ss}" : string.Empty;
                    string fwdResetText = fwdReset.HasValue ? $", сброс в {fwdReset.Value.ToLocalTime():HH:mm:ss}" : string.Empty;
                    string delResetText = delReset.HasValue ? $", сброс в {delReset.Value.ToLocalTime():HH:mm:ss}" : string.Empty;
                    string dlResetText = dlReset.HasValue ? $", сброс в {dlReset.Value.ToLocalTime():HH:mm:ss}" : string.Empty;
                    AppLogger.Info("TelegramService", $"[Rate Persist] Восстановлено фиксированное окно T0+1ч из {RateStateFileName}: Send+Edit={writeCount}/{HourlyRateReferenceLimit} (Send={sendCount}, Edit={captionCount}{writeResetText}), Forward={forwardCount}/{ForwardHourlyRateReferenceLimit}{fwdResetText}, Delete={deleteRpcCount} ({deleteMsgCount}{delResetText}), Download={downloadChunkCount} чанков{dlResetText}.");
                    PersistRateStateNoLock(now);
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("TelegramService", $"[Rate Persist] Повреждён или нечитаем {RateStateFileName}, файл удалён: {ex.Message}");
                    DeletePersistedRateStateNoLock();
                }
            }
        }

        private static void DeletePersistedRateStateNoLock()
        {
            try
            {
                string path = RateStateFilePath;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("TelegramService", $"[Rate Persist] Не удалось удалить {RateStateFileName}: {ex.Message}");
            }
        }

        private static void PersistRateStateNoLock(DateTime nowUtc)
        {
            int capturedDownloadUnsaved = Volatile.Read(ref _unsavedDownloadRateEventsCount);
            var w = _writeFixedWindow.ExportState(nowUtc);
            var f = _forwardFixedWindow.ExportState(nowUtc);
            var d = _deleteFixedWindow.ExportState(nowUtc);
            var dl = _downloadFixedWindow.ExportState(nowUtc);

            bool writeEmpty = !w.WindowStartUtc.HasValue && !w.ForcedResetAtUtc.HasValue && w.PrimaryCount == 0 && w.SecondaryCount == 0;
            bool forwardEmpty = !f.WindowStartUtc.HasValue && !f.ForcedResetAtUtc.HasValue && f.PrimaryCount == 0;
            bool deleteEmpty = !d.WindowStartUtc.HasValue && !d.ForcedResetAtUtc.HasValue && d.PrimaryCount == 0 && d.SecondaryCount == 0;
            bool downloadEmpty = !dl.WindowStartUtc.HasValue && !dl.ForcedResetAtUtc.HasValue && dl.PrimaryCount == 0 && dl.SecondaryCount == 0;

            if (writeEmpty && forwardEmpty && deleteEmpty && downloadEmpty)
            {
                DeletePersistedRateStateNoLock();
                _lastRateStatePersistUtc = nowUtc;
                Interlocked.Exchange(ref _unsavedRateEventsCount, 0);
                if (capturedDownloadUnsaved > 0)
                {
                    Interlocked.Add(ref _unsavedDownloadRateEventsCount, -capturedDownloadUnsaved);
                }
                return;
            }

            try
            {
                var model = new PersistedRateStateFile
                {
                    WriteWindowStartUtc = w.WindowStartUtc,
                    WriteForcedResetAtUtc = w.ForcedResetAtUtc,
                    SendCount = w.PrimaryCount,
                    CaptionCount = w.SecondaryCount,
                    ForwardWindowStartUtc = f.WindowStartUtc,
                    ForwardForcedResetAtUtc = f.ForcedResetAtUtc,
                    ForwardCount = f.PrimaryCount,
                    DeleteWindowStartUtc = d.WindowStartUtc,
                    DeleteRpcCount = d.PrimaryCount,
                    DeleteMessageCount = d.SecondaryCount,
                    DownloadWindowStartUtc = dl.WindowStartUtc,
                    DownloadChunkCount = dl.PrimaryCount
                };
                string json = JsonSerializer.Serialize(model);
                string tmpPath = RateStateFilePath + ".tmp";
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, RateStateFilePath, overwrite: true);
                _lastRateStatePersistUtc = nowUtc;
                Interlocked.Exchange(ref _unsavedRateEventsCount, 0);
                if (capturedDownloadUnsaved > 0)
                {
                    Interlocked.Add(ref _unsavedDownloadRateEventsCount, -capturedDownloadUnsaved);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("TelegramService", $"[Rate Persist] Не удалось сохранить {RateStateFileName}: {ex.Message}");
            }
        }

        private static void PersistRateStateIfNeeded(bool force = false)
        {
            var now = DateTime.UtcNow;
            if (!force)
            {
                int unsaved = Volatile.Read(ref _unsavedRateEventsCount);
                if (unsaved <= 0) return;
                if (unsaved < 25 && _lastRateStatePersistUtc != DateTime.MinValue && (now - _lastRateStatePersistUtc).TotalSeconds < 5.0)
                {
                    return;
                }
            }

            lock (_rateStateFileLock)
            {
                if (!force)
                {
                    int unsaved = _unsavedRateEventsCount;
                    if (unsaved <= 0) return;
                    if (unsaved < 25 && _lastRateStatePersistUtc != DateTime.MinValue && (now - _lastRateStatePersistUtc).TotalSeconds < 5.0)
                    {
                        return;
                    }
                }
                PersistRateStateNoLock(now);
            }
        }

        private static void TryPersistDownloadRateStateIfNeeded()
        {
            if (Volatile.Read(ref _unsavedDownloadRateEventsCount) < DownloadRatePersistBatchSize)
            {
                return;
            }

            if (!Monitor.TryEnter(_rateStateFileLock))
            {
                return;
            }

            try
            {
                if (Volatile.Read(ref _unsavedDownloadRateEventsCount) < DownloadRatePersistBatchSize)
                {
                    return;
                }
                PersistRateStateNoLock(DateTime.UtcNow);
            }
            finally
            {
                Monitor.Exit(_rateStateFileLock);
            }
        }

        public static void FlushPersistedRateState()
        {
            PersistRateStateIfNeeded(force: true);
        }

        private static void LogWriteRateCounterMilestoneIfNeeded(DateTime nowUtc, int total)
        {
            if (total <= 0 || total % 100 != 0) return;
            var state = _writeFixedWindow.ExportState(nowUtc);
            GetWriteHourlyStats(nowUtc, out _, out int sendCount, out int captionCount, out DateTime? resetAtUtc);
            string startText = state.WindowStartUtc.HasValue
                ? state.WindowStartUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                : "—";
            string resetText = resetAtUtc.HasValue
                ? resetAtUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                : "—";
            AppLogger.Info("TelegramService", $"[Rate Counter] Окно Send+Edit: {total}/{HourlyRateReferenceLimit} (Send={sendCount}, Edit={captionCount}, старт окна {startText}, сброс в {resetText}).");
        }

        private static void RecordSendHourlyRequest()
        {
            var now = DateTime.UtcNow;
            int total = _writeFixedWindow.Record(now, primaryDelta: 1, secondaryDelta: 0);
            Interlocked.Increment(ref _unsavedRateEventsCount);
            LogWriteRateCounterMilestoneIfNeeded(now, total);
            PersistRateStateIfNeeded(force: false);
        }

        private static void RecordCaptionHourlyRequest()
        {
            var now = DateTime.UtcNow;
            int total = _writeFixedWindow.Record(now, primaryDelta: 0, secondaryDelta: 1);
            Interlocked.Increment(ref _unsavedRateEventsCount);
            LogWriteRateCounterMilestoneIfNeeded(now, total);
            PersistRateStateIfNeeded(force: false);
        }

        private static void RecordForwardHourlyRequest(int messageCount = 1)
        {
            int count = Math.Max(1, messageCount);
            var now = DateTime.UtcNow;
            int total = _forwardFixedWindow.Record(now, primaryDelta: count, secondaryDelta: 0);
            Interlocked.Add(ref _unsavedRateEventsCount, count);
            if ((total / 100) > (Math.Max(0, total - count) / 100))
            {
                var state = _forwardFixedWindow.ExportState(now);
                GetForwardHourlyStats(now, out DateTime? resetAtUtc);
                string startText = state.WindowStartUtc.HasValue
                    ? state.WindowStartUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "—";
                string resetText = resetAtUtc.HasValue
                    ? resetAtUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "—";
                AppLogger.Info("TelegramService", $"[Rate Counter] Окно Forward: {total}/{ForwardHourlyRateReferenceLimit} (старт окна {startText}, сброс в {resetText}).");
            }
            PersistRateStateIfNeeded(force: false);
        }

        private static void RecordDeleteHourlyRequest(int messageCount)
        {
            int msgDelta = Math.Max(0, messageCount);
            if (msgDelta == 0) return;

            var now = DateTime.UtcNow;
            _deleteFixedWindow.Record(now, primaryDelta: 1, secondaryDelta: msgDelta);
            Interlocked.Increment(ref _unsavedRateEventsCount);
            GetDeleteHourlyStats(now, out int rpcCount, out int totalMessages, out DateTime? resetAtUtc);
            if (rpcCount == 1 || rpcCount % 25 == 0 || (totalMessages / 500) > (Math.Max(0, totalMessages - msgDelta) / 500))
            {
                var state = _deleteFixedWindow.ExportState(now);
                string startText = state.WindowStartUtc.HasValue
                    ? state.WindowStartUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "—";
                string resetText = resetAtUtc.HasValue
                    ? resetAtUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "—";
                AppLogger.Info("TelegramService", $"[Rate Counter] Окно Delete (без лимита): {rpcCount} ({totalMessages} сообщ., старт окна {startText}, сброс в {resetText}).");
            }
            PersistRateStateIfNeeded(force: false);
        }

        public static void RecordDownloadChunkHourlyRequest()
        {
            var now = DateTime.UtcNow;
            int totalChunks = _downloadFixedWindow.Record(now, primaryDelta: 1, secondaryDelta: 0);
            Interlocked.Increment(ref _unsavedDownloadRateEventsCount);
            if (totalChunks == 1 || totalChunks % 500 == 0)
            {
                var state = _downloadFixedWindow.ExportState(now);
                GetDownloadHourlyStats(now, out DateTime? resetAtUtc);
                string startText = state.WindowStartUtc.HasValue
                    ? state.WindowStartUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "—";
                string resetText = resetAtUtc.HasValue
                    ? resetAtUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "—";
                AppLogger.Info("TelegramService", $"[Rate Counter] Окно Download (без лимита): {totalChunks} чанков (старт окна {startText}, сброс в {resetText}).");
            }
            TryPersistDownloadRateStateIfNeeded();
        }

        private void NotifyUploadRatePacing(UploadRateLimitState? state)
        {
            OnUploadRatePacingChanged?.Invoke(state);
        }

        private void ClearWriteCapWait(bool entered)
        {
            if (!entered) return;
            lock (_uploadPacingLock)
            {
                if (_writeCapWaitCount > 0) _writeCapWaitCount--;
                if (_writeCapWaitCount == 0)
                {
                    _activeWriteCapWaitState = null;
                }
            }
        }

        private void ClearForwardCapWait(bool entered)
        {
            if (!entered) return;
            lock (_uploadPacingLock)
            {
                if (_forwardCapWaitCount > 0) _forwardCapWaitCount--;
                if (_forwardCapWaitCount == 0)
                {
                    _activeForwardCapWaitState = null;
                }
            }
        }

        public UploadRateLimitState? GetActiveQuotaCapWaitState()
        {
            var now = DateTime.UtcNow;
            lock (_uploadPacingLock)
            {
                if (_writeCapWaitCount > 0 && _activeWriteCapWaitState != null &&
                    _activeWriteCapWaitState.WaitUntilUtc.HasValue &&
                    _activeWriteCapWaitState.WaitUntilUtc.Value > now)
                {
                    return _activeWriteCapWaitState;
                }
                if (_forwardCapWaitCount > 0 && _activeForwardCapWaitState != null &&
                    _activeForwardCapWaitState.WaitUntilUtc.HasValue &&
                    _activeForwardCapWaitState.WaitUntilUtc.Value > now)
                {
                    return _activeForwardCapWaitState;
                }
                return null;
            }
        }

        public AutoBackupDeferralReason EvaluateAutoBackupWindow(
            out int delaySeconds,
            out string deferralMessage,
            out string deferralReasonTag,
            out bool isDuringUploadQuotaPause,
            out int writeCount,
            out int? secondsUntilReset)
        {
            var now = DateTime.UtcNow;
            writeCount = GetWriteHourlyStats(now, out secondsUntilReset, out _, out _, out DateTime? resetAtUtc);
            isDuringUploadQuotaPause = false;

            if (writeCount >= BackupHourlyCapThreshold && resetAtUtc.HasValue && resetAtUtc.Value > now)
            {
                delaySeconds = Math.Max(10, (secondsUntilReset ?? 30) + 5);
                deferralMessage = $"Автоматический бэкап отложен до сброса часовой квоты {resetAtUtc.Value.ToLocalTime():HH:mm:ss}: лимит Send+Edit почти исчерпан ({writeCount}/{HourlyRateReferenceLimit}, порог автобэкапа {BackupHourlyCapThreshold}).";
                deferralReasonTag = "до сброса часовой квоты";
                return AutoBackupDeferralReason.BackupQuotaCapReached;
            }

            int activePipelines = Volatile.Read(ref _activeUploadPipelineCount);
            int pendingUploads = Volatile.Read(ref _pendingUploadsCount);
            bool uploadsPausedManually = _uploadsPauseGate.IsPaused;

            int capWaitCount;
            DateTime? activeCapResetUtc;
            lock (_uploadPacingLock)
            {
                capWaitCount = _writeCapWaitCount;
                activeCapResetUtc = _activeWriteCapWaitState?.WaitUntilUtc;
            }

            if (activePipelines > 0 && activePipelines == capWaitCount && activeCapResetUtc.HasValue && activeCapResetUtc.Value > now)
            {
                int remainingCapSec = Math.Max(1, (int)Math.Ceiling((activeCapResetUtc.Value - now).TotalSeconds));
                isDuringUploadQuotaPause = true;
                secondsUntilReset = remainingCapSec;

                if (remainingCapSec < BackupQuotaCapResetMarginSeconds)
                {
                    delaySeconds = remainingCapSec + 5;
                    deferralMessage = $"Автоматический бэкап отложен до сброса потолка квоты {activeCapResetUtc.Value.ToLocalTime():HH:mm:ss}: до возобновления отправки файлов осталось {remainingCapSec} сек.";
                    deferralReasonTag = "до сброса часовой квоты";
                    return AutoBackupDeferralReason.QuotaCapResetSoon;
                }

                delaySeconds = 0;
                deferralMessage = string.Empty;
                deferralReasonTag = string.Empty;
                return AutoBackupDeferralReason.None;
            }

            if (activePipelines > 0 || (!uploadsPausedManually && pendingUploads > 0))
            {
                delaySeconds = 30;
                deferralMessage = "Автоматический бэкап отложен: выполняется активная отправка файлов в Telegram.";
                deferralReasonTag = "из-за активной отправки файлов в Telegram";
                return AutoBackupDeferralReason.ActiveUploads;
            }

            delaySeconds = 0;
            deferralMessage = string.Empty;
            deferralReasonTag = string.Empty;
            return AutoBackupDeferralReason.None;
        }

        public OverlayRestrictionSnapshot GetActiveOverlayRestrictionSnapshot()
        {
            return new OverlayRestrictionSnapshot
            {
                Floods = GetActiveFloodBannerStates(),
                QuotaCapWait = GetActiveQuotaCapWaitState(),
                VirtualForward = GetCurrentVirtualForwardProgress(),
                ChannelMigration = GetCurrentChannelMigrationProgress()
            };
        }

        private async Task WaitForUploadPreventivePacingAsync(string fileName, CancellationToken cancellationToken, int sendMessageMultiplier = 1)
        {
            var now = DateTime.UtcNow;
            var (baseDelayMs, secondsUntilReset, _, sendCount, captionCount, resetAtUtc) = GetWriteHourlyRateTierInfo(now, out int countInHour);

            if (countInHour >= UploadHourlyCapThreshold && resetAtUtc.HasValue && resetAtUtc.Value > now)
            {
                _wasUploadRateWarningActive = true;
                DateTime targetResetUtc = resetAtUtc.Value;
                int waitSecondsCeil = Math.Max(1, (int)Math.Ceiling((targetResetUtc - now).TotalSeconds));

                if (_lastLoggedUploadCapResetUtc != targetResetUtc)
                {
                    _lastLoggedUploadCapResetUtc = targetResetUtc;
                    AppLogger.Warn("TelegramService", $"[Upload Rate Pacing] Окно Send+Edit достигло потолка {countInHour}/{HourlyRateReferenceLimit} (Send={sendCount}, Edit={captionCount}, порог {UploadHourlyCapThreshold}): превентивная пауза отправки до сброса в {targetResetUtc.ToLocalTime():HH:mm:ss} ({waitSecondsCeil} сек).");
                }

                var capState = new UploadRateLimitState
                {
                    RequestsInLastHour = countInHour,
                    HourlyLimit = HourlyRateReferenceLimit,
                    PreventiveThreshold = UploadHourlySlowdownStartThreshold,
                    CapThreshold = UploadHourlyCapThreshold,
                    DelayMs = UploadHourlySlowdownDelayMs,
                    IsWaitingNow = true,
                    IsCapWait = true,
                    FileName = fileName,
                    WaitUntilUtc = targetResetUtc,
                    WindowResetAtUtc = targetResetUtc,
                    InitialWaitSeconds = waitSecondsCeil,
                    SecondsUntilWindowDecay = waitSecondsCeil,
                    IsForward = false
                };

                bool enteredWriteCapWait = false;
                lock (_uploadPacingLock)
                {
                    _writeCapWaitCount++;
                    enteredWriteCapWait = true;
                    _activeWriteCapWaitState = capState;
                }
                NotifyUploadRatePacing(capState);

                try
                {
                    await WaitUntilUtcWakeableAsync(() => GetWriteQuotaCapWaitUntilUtc(UploadHourlyCapThreshold), null, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    ClearWriteCapWait(enteredWriteCapWait);
                    enteredWriteCapWait = false;
                    NotifyUploadRatePacing(GetActiveQuotaCapWaitState());
                    throw;
                }
                finally
                {
                    if (enteredWriteCapWait)
                    {
                        ClearWriteCapWait(true);
                        enteredWriteCapWait = false;
                    }
                }

                _lastLoggedUploadPreventiveDelayMs = 0;
                _lastLoggedUploadCapResetUtc = DateTime.MinValue;
                _wasUploadRateWarningActive = false;
                var (_, _, _, _, _, _) = GetWriteHourlyRateTierInfo(DateTime.UtcNow, out int afterResetCount);
                AppLogger.Info("TelegramService", $"[Upload Rate Pacing] Окно Send+Edit сброшено ({afterResetCount}/{HourlyRateReferenceLimit}): превентивная пауза снята, продолжаем отправку.");
                NotifyUploadRatePacing(GetActiveQuotaCapWaitState());
                PersistRateStateIfNeeded(force: false);
                return;
            }

            if (baseDelayMs <= 0)
            {
                if (_lastLoggedUploadPreventiveDelayMs > 0 || _wasUploadRateWarningActive)
                {
                    _lastLoggedUploadPreventiveDelayMs = 0;
                    _lastLoggedUploadCapResetUtc = DateTime.MinValue;
                    _wasUploadRateWarningActive = false;
                    AppLogger.Info("TelegramService", $"[Upload Rate Pacing] Общее окно Send+Edit в норме ({countInHour}/{HourlyRateReferenceLimit}): превентивное замедление снято.");
                    NotifyUploadRatePacing(null);
                }
                PersistRateStateIfNeeded(force: false);
                return;
            }

            _wasUploadRateWarningActive = true;
            if (baseDelayMs != _lastLoggedUploadPreventiveDelayMs)
            {
                _lastLoggedUploadPreventiveDelayMs = baseDelayMs;
                string resetHint = resetAtUtc.HasValue ? $", сброс окна в {resetAtUtc.Value.ToLocalTime():HH:mm:ss}" : string.Empty;
                string breakdown = captionCount > 0 ? $" (Send={sendCount}, Edit={captionCount})" : string.Empty;
                AppLogger.Warn("TelegramService", $"[Upload Rate Pacing] Окно Send+Edit ({countInHour}/{HourlyRateReferenceLimit}{breakdown}): активировано мягкое замедление {baseDelayMs / 1000.0:F1} сек на запрос{resetHint}.");
            }

            int softWaitSec = Math.Max(1, (int)Math.Ceiling(baseDelayMs / 1000.0));
            NotifyUploadRatePacing(new UploadRateLimitState
            {
                RequestsInLastHour = countInHour,
                HourlyLimit = HourlyRateReferenceLimit,
                PreventiveThreshold = UploadHourlySlowdownStartThreshold,
                CapThreshold = UploadHourlyCapThreshold,
                DelayMs = baseDelayMs,
                IsWaitingNow = true,
                IsCapWait = false,
                FileName = fileName,
                WaitUntilUtc = now.AddMilliseconds(baseDelayMs),
                WindowResetAtUtc = resetAtUtc,
                InitialWaitSeconds = softWaitSec,
                SecondsUntilWindowDecay = secondsUntilReset,
                IsForward = false
            });

            try
            {
                await Task.Delay(baseDelayMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                NotifyUploadRatePacing(null);
                throw;
            }

            var (refreshedDelayMs, refreshedResetSec, _, _, _, refreshedResetUtc) = GetWriteHourlyRateTierInfo(DateTime.UtcNow, out int refreshedCount);
            if (refreshedDelayMs <= 0 && refreshedCount < UploadHourlyCapThreshold)
            {
                if (_lastLoggedUploadPreventiveDelayMs > 0)
                {
                    _lastLoggedUploadPreventiveDelayMs = 0;
                    AppLogger.Info("TelegramService", $"[Upload Rate Pacing] Общее окно Send+Edit сброшено ({refreshedCount}/{HourlyRateReferenceLimit}): превентивное замедление снято.");
                }
                _wasUploadRateWarningActive = false;
                NotifyUploadRatePacing(null);
                return;
            }

            NotifyUploadRatePacing(new UploadRateLimitState
            {
                RequestsInLastHour = refreshedCount,
                HourlyLimit = HourlyRateReferenceLimit,
                PreventiveThreshold = UploadHourlySlowdownStartThreshold,
                CapThreshold = UploadHourlyCapThreshold,
                DelayMs = refreshedDelayMs > 0 ? refreshedDelayMs : UploadHourlySlowdownDelayMs,
                IsWaitingNow = false,
                IsCapWait = refreshedCount >= UploadHourlyCapThreshold,
                FileName = fileName,
                WindowResetAtUtc = refreshedResetUtc,
                SecondsUntilWindowDecay = refreshedResetSec,
                IsForward = false
            });
        }

        private async Task WaitForCaptionQuotaCapIfNeededAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await _captionsPauseGate.WaitIfPausedAsync(token);
                var now = DateTime.UtcNow;
                int writeCount = GetWriteHourlyStats(now, out int? resetSec, out int sendCount, out int captionCount, out DateTime? resetAtUtc);
                if (writeCount < CaptionHourlyCapThreshold || !resetAtUtc.HasValue || resetAtUtc.Value <= now)
                {
                    if (_lastLoggedCaptionCapResetUtc != DateTime.MinValue)
                    {
                        _lastLoggedCaptionCapResetUtc = DateTime.MinValue;
                        AppLogger.Info("TelegramService", $"[Caption Pacing] Резервная пауза подписей снята после сброса окна ({writeCount}/{HourlyRateReferenceLimit}).");
                    }
                    return;
                }

                DateTime targetResetUtc = resetAtUtc.Value;
                if (_lastLoggedCaptionCapResetUtc != targetResetUtc)
                {
                    _lastLoggedCaptionCapResetUtc = targetResetUtc;
                    AppLogger.Warn("TelegramService", $"[Caption Pacing] Достигнут резервный порог подписей {writeCount}/{HourlyRateReferenceLimit} (Send={sendCount}, Edit={captionCount}, порог {CaptionHourlyCapThreshold}): пауза очереди подписей до {targetResetUtc.ToLocalTime():HH:mm:ss} (резерв под отправку файлов).");
                    int pendingCount = _repository?.GetPendingCaptionCount() ?? 0;
                    OnCaptionRateTierReached?.Invoke(new CaptionRateNoticeState
                    {
                        RequestsInLastHour = writeCount,
                        HourlyLimit = HourlyRateReferenceLimit,
                        DelayMs = 1,
                        PendingQueueCount = pendingCount,
                        SecondsUntilWindowDecay = resetSec,
                        IsCapPaused = true,
                        WindowResetAtUtc = targetResetUtc
                    });
                }

                await WaitUntilUtcWakeableAsync(() => GetWriteQuotaCapWaitUntilUtc(CaptionHourlyCapThreshold), null, token);
            }
        }

        private async Task WaitForForwardQuotaCapIfNeededAsync(
            AsyncPauseGate? pauseGate,
            CancellationToken token,
            Action<DateTime?>? onPauseChanged = null,
            bool notifyUi = false,
            string? fileLabel = null)
        {
            bool waited = false;
            bool enteredForwardCapWait = false;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (pauseGate != null)
                    {
                        await pauseGate.WaitIfPausedAsync(token);
                    }

                    var now = DateTime.UtcNow;
                    int forwardCount = GetForwardHourlyStats(now, out DateTime? resetAtUtc);
                    if (forwardCount < ForwardHourlyCapThreshold || !resetAtUtc.HasValue || resetAtUtc.Value <= now)
                    {
                        if (waited)
                        {
                            _lastLoggedForwardCapResetUtc = DateTime.MinValue;
                            AppLogger.Info("TelegramService", $"[Forward Rate Pacing] Окно межканальной пересылки сброшено ({forwardCount}/{ForwardHourlyRateReferenceLimit}): пересылка возобновлена.");
                        }
                        PersistRateStateIfNeeded(force: false);
                        return;
                    }

                    DateTime targetResetUtc = resetAtUtc.Value;
                    int waitSec = Math.Max(1, (int)Math.Ceiling((targetResetUtc - now).TotalSeconds));
                    if (_lastLoggedForwardCapResetUtc != targetResetUtc)
                    {
                        _lastLoggedForwardCapResetUtc = targetResetUtc;
                        AppLogger.Warn("TelegramService", $"[Forward Rate Pacing] Межканальная пересылка достигла потолка {forwardCount}/{ForwardHourlyRateReferenceLimit} (порог {ForwardHourlyCapThreshold}): превентивная пауза до сброса в {targetResetUtc.ToLocalTime():HH:mm:ss} ({waitSec} сек).");
                    }

                    waited = true;
                    onPauseChanged?.Invoke(targetResetUtc);
                    if (notifyUi)
                    {
                        var capState = new UploadRateLimitState
                        {
                            RequestsInLastHour = forwardCount,
                            HourlyLimit = ForwardHourlyRateReferenceLimit,
                            PreventiveThreshold = ForwardHourlyCapThreshold,
                            CapThreshold = ForwardHourlyCapThreshold,
                            DelayMs = 1,
                            IsWaitingNow = true,
                            IsCapWait = true,
                            FileName = fileLabel ?? string.Empty,
                            WaitUntilUtc = targetResetUtc,
                            WindowResetAtUtc = targetResetUtc,
                            InitialWaitSeconds = waitSec,
                            SecondsUntilWindowDecay = waitSec,
                            IsForward = true
                        };

                        lock (_uploadPacingLock)
                        {
                            if (!enteredForwardCapWait)
                            {
                                _forwardCapWaitCount++;
                                enteredForwardCapWait = true;
                            }
                            _activeForwardCapWaitState = capState;
                        }
                        NotifyUploadRatePacing(capState);
                    }

                    try
                    {
                        await WaitUntilUtcWakeableAsync(() => GetForwardQuotaCapWaitUntilUtc(), null, token);
                    }
                    finally
                    {
                        onPauseChanged?.Invoke(null);
                    }
                }
            }
            finally
            {
                ClearForwardCapWait(enteredForwardCapWait);
                if (notifyUi && waited)
                {
                    NotifyUploadRatePacing(GetActiveQuotaCapWaitState());
                }
            }
        }

        private sealed class PersistedFloodState
        {
            public DateTime FloodWaitUntilUtc { get; set; }
            public int InitialSeconds { get; set; }
            public bool IsUploadStopped { get; set; }
            public bool IsDownload { get; set; }
            public bool IsPremiumWait { get; set; }
            public string? FileName { get; set; }
            public FloodWaitScope? Scope { get; set; }
        }

        private sealed class PersistedFloodStateFile
        {
            public List<PersistedFloodState>? Entries { get; set; }
            // Поля для обратной совместимости со старым однослотовым форматом flood_state.json
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public DateTime FloodWaitUntilUtc { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public int InitialSeconds { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public bool IsUploadStopped { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public bool IsDownload { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public bool IsPremiumWait { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public string? FileName { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public FloodWaitScope? Scope { get; set; }
        }

        private static int GetBannerPriority(FloodWaitScope scope, bool isUploadStopped)
        {
            if (isUploadStopped) return 4;
            return scope switch
            {
                FloodWaitScope.Download => 3,
                FloodWaitScope.Upload => 3,
                FloodWaitScope.Forward => 2,
                FloodWaitScope.General => 2,
                FloodWaitScope.Background => 1,
                FloodWaitScope.Caption => 0,
                _ => 1
            };
        }

        private static List<PersistedFloodState> CollectPersistableEntriesLocked(DateTime nowUtc)
        {
            return _activeFloodBanners.Values
                .Where(b => b.FloodWaitUntilUtc > nowUtc && b.InitialSeconds > FloodPersistThresholdSeconds)
                .OrderByDescending(b => GetBannerPriority(b.Scope, b.IsUploadStopped))
                .ThenByDescending(b => b.FloodWaitUntilUtc)
                .Select(b => new PersistedFloodState
                {
                    FloodWaitUntilUtc = b.FloodWaitUntilUtc,
                    InitialSeconds = Math.Max(1, b.InitialSeconds),
                    IsUploadStopped = b.IsUploadStopped,
                    IsDownload = b.IsDownload,
                    IsPremiumWait = b.IsPremiumWait,
                    FileName = b.FileName,
                    Scope = b.Scope
                })
                .ToList();
        }

        private static void WriteOrDeletePersistedFloodState()
        {
            lock (_floodStateFileLock)
            {
                List<PersistedFloodState> entries;
                lock (_uploadPacingLock)
                {
                    entries = CollectPersistableEntriesLocked(DateTime.UtcNow);
                }

                if (entries.Count == 0)
                {
                    DeletePersistedFloodStateNoLock();
                    return;
                }

                try
                {
                    var fileModel = new PersistedFloodStateFile { Entries = entries };
                    var options = new JsonSerializerOptions { WriteIndented = true };
                    string json = JsonSerializer.Serialize(fileModel, options);
                    File.WriteAllText(FloodStateFilePath, json);
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("TelegramService", $"[Flood Persist] Не удалось сохранить состояние FLOOD_WAIT в {FloodStateFileName}: {ex.Message}");
                }
            }
        }

        private static void DeletePersistedFloodStateNoLock()
        {
            try
            {
                string path = FloodStateFilePath;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("TelegramService", $"[Flood Persist] Не удалось удалить {FloodStateFileName}: {ex.Message}");
            }
        }

        private static void LoadPersistedFloodState()
        {
            lock (_floodStateFileLock)
            {
                string path = FloodStateFilePath;
                if (!File.Exists(path)) return;

                try
                {
                    string json = File.ReadAllText(path);
                    var fileModel = JsonSerializer.Deserialize<PersistedFloodStateFile>(json);
                    if (fileModel == null)
                    {
                        DeletePersistedFloodStateNoLock();
                        return;
                    }

                    List<PersistedFloodState> rawEntries;
                    if (fileModel.Entries != null && fileModel.Entries.Count > 0)
                    {
                        rawEntries = fileModel.Entries;
                    }
                    else if (fileModel.InitialSeconds > 0 && fileModel.FloodWaitUntilUtc != DateTime.MinValue)
                    {
                        rawEntries = new List<PersistedFloodState>
                        {
                            new PersistedFloodState
                            {
                                FloodWaitUntilUtc = fileModel.FloodWaitUntilUtc,
                                InitialSeconds = fileModel.InitialSeconds,
                                IsUploadStopped = fileModel.IsUploadStopped,
                                IsDownload = fileModel.IsDownload,
                                IsPremiumWait = fileModel.IsPremiumWait,
                                FileName = fileModel.FileName,
                                Scope = fileModel.Scope
                            }
                        };
                    }
                    else
                    {
                        DeletePersistedFloodStateNoLock();
                        return;
                    }

                    var now = DateTime.UtcNow;
                    int restoredCount = 0;
                    bool hadExpiredEntries = false;

                    foreach (var state in rawEntries)
                    {
                        if (state == null || state.InitialSeconds <= 0 || state.FloodWaitUntilUtc == DateTime.MinValue)
                        {
                            hadExpiredEntries = true;
                            continue;
                        }

                        DateTime untilUtc = state.FloodWaitUntilUtc.Kind == DateTimeKind.Unspecified
                            ? DateTime.SpecifyKind(state.FloodWaitUntilUtc, DateTimeKind.Utc)
                            : state.FloodWaitUntilUtc.ToUniversalTime();

                        if (untilUtc <= now)
                        {
                            hadExpiredEntries = true;
                            continue;
                        }

                        FloodWaitScope resolvedScope = state.Scope ?? (state.IsUploadStopped
                            ? FloodWaitScope.Upload
                            : (state.IsDownload ? FloodWaitScope.Download : FloodWaitScope.General));

                        int remainingSec = Math.Max(1, (int)Math.Ceiling((untilUtc - now).TotalSeconds));
                        int initialSec = Math.Max(remainingSec, state.InitialSeconds);
                        bool isPremiumWait = state.IsPremiumWait;
                        bool effectiveUploadStopped = !isPremiumWait && state.IsUploadStopped;
                        bool effectiveDownload = resolvedScope == FloodWaitScope.Download && !effectiveUploadStopped;

                        lock (_uploadPacingLock)
                        {
                            if (!_activeFloodBanners.TryGetValue(resolvedScope, out var existing) || untilUtc > existing.FloodWaitUntilUtc)
                            {
                                _activeFloodBanners[resolvedScope] = new ActiveFloodBannerState
                                {
                                    Scope = resolvedScope,
                                    FloodWaitUntilUtc = untilUtc,
                                    InitialSeconds = existing != null ? Math.Max(existing.InitialSeconds, initialSec) : initialSec,
                                    IsUploadStopped = (existing?.IsUploadStopped == true) || effectiveUploadStopped,
                                    IsDownload = effectiveDownload,
                                    IsPremiumWait = (existing != null && !existing.IsPremiumWait) ? false : isPremiumWait,
                                    FileName = !string.IsNullOrWhiteSpace(state.FileName) ? state.FileName : existing?.FileName
                                };
                            }

                            if (!isPremiumWait && resolvedScope == FloodWaitScope.Upload)
                            {
                                if (untilUtc > _uploadActiveFloodUntilUtc)
                                {
                                    _uploadActiveFloodUntilUtc = untilUtc;
                                }
                                if (effectiveUploadStopped && untilUtc > _uploadHardStopUntilUtc)
                                {
                                    _uploadHardStopUntilUtc = untilUtc;
                                }
                            }
                            else if (!isPremiumWait && resolvedScope == FloodWaitScope.Forward)
                            {
                                if (effectiveUploadStopped && untilUtc > _forwardHardStopUntilUtc)
                                {
                                    _forwardHardStopUntilUtc = untilUtc;
                                }
                            }
                        }

                        if (!isPremiumWait)
                        {
                            switch (resolvedScope)
                            {
                                case FloodWaitScope.Download:
                                    if (untilUtc > _downloadFloodWaitUntilUtc)
                                    {
                                        _downloadFloodWaitUntilUtc = untilUtc;
                                    }
                                    _globalPacingLock.Wait();
                                    try
                                    {
                                        if (untilUtc > _nextAllowedSendUtc)
                                        {
                                            _nextAllowedSendUtc = untilUtc;
                                        }
                                    }
                                    finally
                                    {
                                        _globalPacingLock.Release();
                                    }
                                    break;

                                case FloodWaitScope.Caption:
                                    if (untilUtc > _captionFloodWaitUntilUtc)
                                    {
                                        _captionFloodWaitUntilUtc = untilUtc;
                                    }
                                    _captionPacingLock.Wait();
                                    try
                                    {
                                        if (untilUtc > _nextCaptionAllowedSendUtc)
                                        {
                                            _nextCaptionAllowedSendUtc = untilUtc;
                                        }
                                    }
                                    finally
                                    {
                                        _captionPacingLock.Release();
                                    }
                                    break;

                                case FloodWaitScope.Background:
                                    if (untilUtc > _backgroundFloodWaitUntilUtc)
                                    {
                                        _backgroundFloodWaitUntilUtc = untilUtc;
                                    }
                                    _backgroundPacingLock.Wait();
                                    try
                                    {
                                        if (untilUtc > _nextBackgroundAllowedSendUtc)
                                        {
                                            _nextBackgroundAllowedSendUtc = untilUtc;
                                        }
                                    }
                                    finally
                                    {
                                        _backgroundPacingLock.Release();
                                    }
                                    break;

                                case FloodWaitScope.Forward:
                                    if (untilUtc > _forwardFloodWaitUntilUtc)
                                    {
                                        _forwardFloodWaitUntilUtc = untilUtc;
                                    }
                                    _forwardPacingLock.Wait();
                                    try
                                    {
                                        if (untilUtc > _nextForwardAllowedSendUtc)
                                        {
                                            _nextForwardAllowedSendUtc = untilUtc;
                                        }
                                    }
                                    finally
                                    {
                                        _forwardPacingLock.Release();
                                    }
                                    break;

                                case FloodWaitScope.General:
                                    if (untilUtc > _sessionFloodWaitUntilUtc)
                                    {
                                        _sessionFloodWaitUntilUtc = untilUtc;
                                    }
                                    break;
                            }
                        }

                        restoredCount++;
                        string floodName = isPremiumWait ? "FLOOD_PREMIUM_WAIT" : "FLOOD_WAIT";
                        AppLogger.Warn("TelegramService", $"[Flood Persist] Восстановлен активный {floodName} ({resolvedScope}) из {FloodStateFileName}: осталось {remainingSec} из {initialSec} сек (до {untilUtc.ToLocalTime():HH:mm:ss}, stop={effectiveUploadStopped}, download={effectiveDownload}).");
                    }

                    if (restoredCount == 0)
                    {
                        DeletePersistedFloodStateNoLock();
                        AppLogger.Info("TelegramService", "[Flood Persist] Таймеры сохранённых FLOOD_WAIT уже истекли — файл flood_state.json очищен.");
                    }
                    else if (hadExpiredEntries)
                    {
                        List<PersistedFloodState> cleaned;
                        lock (_uploadPacingLock)
                        {
                            cleaned = CollectPersistableEntriesLocked(now);
                        }
                        if (cleaned.Count == 0)
                        {
                            DeletePersistedFloodStateNoLock();
                        }
                        else
                        {
                            var updatedModel = new PersistedFloodStateFile { Entries = cleaned };
                            var options = new JsonSerializerOptions { WriteIndented = true };
                            File.WriteAllText(FloodStateFilePath, JsonSerializer.Serialize(updatedModel, options));
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("TelegramService", $"[Flood Persist] Ошибка чтения {FloodStateFileName} ({ex.Message}) — файл сброшен.");
                    DeletePersistedFloodStateNoLock();
                }
            }
        }

        private static void RecordFloodStateAndPersist(int waitSeconds, bool isUploadStopped, string? fileName, bool isDownload, FloodWaitScope scope = FloodWaitScope.General, bool isPremiumWait = false)
        {
            if (waitSeconds <= 0) return;

            bool shouldWriteFile = false;
            lock (_uploadPacingLock)
            {
                var now = DateTime.UtcNow;
                var candidateUntil = now.AddSeconds(waitSeconds);
                bool hasExisting = _activeFloodBanners.TryGetValue(scope, out var existing) && now < existing.FloodWaitUntilUtc;

                bool effectiveIsDownload = (scope == FloodWaitScope.Download || isDownload) &&
                                           !isUploadStopped &&
                                           scope != FloodWaitScope.Caption &&
                                           scope != FloodWaitScope.Background &&
                                           scope != FloodWaitScope.Forward;

                if (!hasExisting || existing == null)
                {
                    var created = new ActiveFloodBannerState
                    {
                        Scope = scope,
                        FloodWaitUntilUtc = candidateUntil,
                        InitialSeconds = waitSeconds,
                        IsUploadStopped = isUploadStopped,
                        IsDownload = effectiveIsDownload,
                        IsPremiumWait = isPremiumWait,
                        FileName = !string.IsNullOrWhiteSpace(fileName) ? fileName : null
                    };
                    _activeFloodBanners[scope] = created;
                    if (created.InitialSeconds > FloodPersistThresholdSeconds)
                    {
                        shouldWriteFile = true;
                    }
                }
                else
                {
                    bool upgradedToStop = isUploadStopped && !existing.IsUploadStopped;
                    bool upgradedFromPremiumToFlood = !isPremiumWait && existing.IsPremiumWait;
                    if (isPremiumWait && !existing.IsPremiumWait)
                    {
                        // Не перебиваем активный обычный FLOOD_WAIT уведомлением FLOOD_PREMIUM_WAIT
                        if (string.IsNullOrWhiteSpace(existing.FileName) && !string.IsNullOrWhiteSpace(fileName))
                        {
                            existing.FileName = fileName;
                            if (existing.InitialSeconds > FloodPersistThresholdSeconds)
                            {
                                shouldWriteFile = true;
                            }
                        }
                    }
                    else
                    {
                        bool extendsSignificantly = upgradedToStop || upgradedFromPremiumToFlood || candidateUntil > existing.FloodWaitUntilUtc.AddSeconds(2);
                        if (extendsSignificantly)
                        {
                            if (upgradedFromPremiumToFlood || candidateUntil > existing.FloodWaitUntilUtc)
                            {
                                existing.FloodWaitUntilUtc = candidateUntil;
                            }
                            existing.InitialSeconds = upgradedFromPremiumToFlood
                                ? waitSeconds
                                : Math.Max(waitSeconds, existing.InitialSeconds);
                            existing.IsUploadStopped = existing.IsUploadStopped || isUploadStopped;
                            existing.IsDownload = effectiveIsDownload && !existing.IsUploadStopped;
                            existing.IsPremiumWait = isPremiumWait;
                            if (!string.IsNullOrWhiteSpace(fileName))
                            {
                                existing.FileName = fileName;
                            }
                            if (existing.InitialSeconds > FloodPersistThresholdSeconds)
                            {
                                shouldWriteFile = true;
                            }
                        }
                        else if (string.IsNullOrWhiteSpace(existing.FileName) && !string.IsNullOrWhiteSpace(fileName))
                        {
                            existing.FileName = fileName;
                            if (existing.InitialSeconds > FloodPersistThresholdSeconds)
                            {
                                shouldWriteFile = true;
                            }
                        }
                    }
                }
            }

            if (shouldWriteFile)
            {
                WriteOrDeletePersistedFloodState();
            }
        }

        public void ClearPersistedFloodStateIfExpired()
        {
            bool changed = false;
            var now = DateTime.UtcNow;

            if (_sessionFloodWaitUntilUtc != DateTime.MinValue && now >= _sessionFloodWaitUntilUtc)
                _sessionFloodWaitUntilUtc = DateTime.MinValue;
            if (_downloadFloodWaitUntilUtc != DateTime.MinValue && now >= _downloadFloodWaitUntilUtc)
                _downloadFloodWaitUntilUtc = DateTime.MinValue;
            if (_captionFloodWaitUntilUtc != DateTime.MinValue && now >= _captionFloodWaitUntilUtc)
                _captionFloodWaitUntilUtc = DateTime.MinValue;
            if (_backgroundFloodWaitUntilUtc != DateTime.MinValue && now >= _backgroundFloodWaitUntilUtc)
                _backgroundFloodWaitUntilUtc = DateTime.MinValue;
            if (_forwardFloodWaitUntilUtc != DateTime.MinValue && now >= _forwardFloodWaitUntilUtc)
                _forwardFloodWaitUntilUtc = DateTime.MinValue;

            lock (_uploadPacingLock)
            {
                if (_uploadHardStopUntilUtc != DateTime.MinValue && now >= _uploadHardStopUntilUtc)
                {
                    _uploadHardStopUntilUtc = DateTime.MinValue;
                }
                if (_forwardHardStopUntilUtc != DateTime.MinValue && now >= _forwardHardStopUntilUtc)
                {
                    _forwardHardStopUntilUtc = DateTime.MinValue;
                }

                if (_activeFloodBanners.Count > 0)
                {
                    var expiredEntries = _activeFloodBanners
                        .Where(kv => now >= kv.Value.FloodWaitUntilUtc)
                        .Select(kv => (Scope: kv.Key, IsPremiumWait: kv.Value.IsPremiumWait))
                        .ToList();

                    if (expiredEntries.Count > 0)
                    {
                        foreach (var expired in expiredEntries)
                        {
                            _activeFloodBanners.Remove(expired.Scope);
                            string expiredFloodCode = expired.IsPremiumWait ? "FLOOD_PREMIUM_WAIT" : "FLOOD_WAIT";
                            AppLogger.Info("TelegramService", $"[FloodWait] Ограничение {expiredFloodCode} ({expired.Scope}) истекло и снято.");
                        }
                        changed = true;
                    }
                }
                else
                {
                    changed = File.Exists(FloodStateFilePath);
                }
            }

            if (changed)
            {
                WriteOrDeletePersistedFloodState();
            }
        }

        public List<ActiveFloodBannerState> GetActiveFloodBannerStates()
        {
            bool needCleanup = false;
            var result = new List<ActiveFloodBannerState>();
            lock (_uploadPacingLock)
            {
                var now = DateTime.UtcNow;
                foreach (var entry in _activeFloodBanners.Values)
                {
                    if (entry.FloodWaitUntilUtc > now)
                    {
                        result.Add(new ActiveFloodBannerState
                        {
                            Scope = entry.Scope,
                            FloodWaitUntilUtc = entry.FloodWaitUntilUtc,
                            InitialSeconds = Math.Max(1, entry.InitialSeconds),
                            IsUploadStopped = entry.IsUploadStopped,
                            IsDownload = entry.IsDownload,
                            IsPremiumWait = entry.IsPremiumWait,
                            FileName = entry.FileName
                        });
                    }
                    else
                    {
                        needCleanup = true;
                    }
                }
            }

            if (needCleanup)
            {
                ClearPersistedFloodStateIfExpired();
            }

            return result
                .OrderByDescending(b => GetBannerPriority(b.Scope, b.IsUploadStopped))
                .ThenByDescending(b => b.FloodWaitUntilUtc)
                .ToList();
        }

        public bool TryGetActiveFloodBannerState(
            out int remainingSeconds,
            out int initialSeconds,
            out bool isUploadStopped,
            out string? fileName,
            out bool isDownload,
            out FloodWaitScope scope)
        {
            return TryGetActiveFloodBannerState(
                out remainingSeconds,
                out initialSeconds,
                out isUploadStopped,
                out fileName,
                out isDownload,
                out scope,
                out _);
        }

        public bool TryGetActiveFloodBannerState(
            out int remainingSeconds,
            out int initialSeconds,
            out bool isUploadStopped,
            out string? fileName,
            out bool isDownload,
            out FloodWaitScope scope,
            out bool isPremiumWait)
        {
            var active = GetActiveFloodBannerStates();
            if (active.Count > 0)
            {
                var top = active[0];
                remainingSeconds = Math.Max(1, top.RemainingSeconds);
                initialSeconds = Math.Max(remainingSeconds, top.InitialSeconds);
                isUploadStopped = top.IsUploadStopped;
                fileName = top.FileName;
                isDownload = top.IsDownload;
                scope = top.Scope;
                isPremiumWait = top.IsPremiumWait;
                return true;
            }

            remainingSeconds = 0;
            initialSeconds = 0;
            isUploadStopped = false;
            fileName = null;
            isDownload = false;
            scope = FloodWaitScope.General;
            isPremiumWait = false;
            return false;
        }

        private static void NotifyFloodWaitBanner(int waitSeconds, bool isUploadStopped, string? fileName, bool isDownload, FloodWaitScope scope = FloodWaitScope.General, bool isPremiumWait = false)
        {
            var instance = _activeInstance;
            if (instance == null || waitSeconds <= 0) return;

            var now = DateTime.UtcNow;
            lock (_uploadPacingLock)
            {
                if (!isUploadStopped &&
                    _lastFloodBannerNotifyByScopeUtc.TryGetValue(scope, out var lastScopeNotifyUtc) &&
                    (now - lastScopeNotifyUtc).TotalMilliseconds < 800)
                {
                    return;
                }
                _lastFloodBannerNotifyByScopeUtc[scope] = now;
            }

            instance.OnFloodWaitDetected?.Invoke(waitSeconds, isUploadStopped, fileName, isDownload, scope, isPremiumWait);
        }

        private static bool TryGetRemainingUploadHardStopSeconds(out int remainingSeconds, out DateTime hardStopUntilUtc)
        {
            bool needCleanup = false;
            lock (_uploadPacingLock)
            {
                var now = DateTime.UtcNow;
                if (_uploadHardStopUntilUtc > now)
                {
                    remainingSeconds = Math.Max(1, (int)Math.Ceiling((_uploadHardStopUntilUtc - now).TotalSeconds));
                    hardStopUntilUtc = _uploadHardStopUntilUtc;
                    return true;
                }

                if (_uploadHardStopUntilUtc != DateTime.MinValue)
                {
                    _uploadHardStopUntilUtc = DateTime.MinValue;
                    needCleanup = true;
                }
            }

            if (needCleanup)
            {
                _activeInstance?.ClearPersistedFloodStateIfExpired();
            }

            remainingSeconds = 0;
            hardStopUntilUtc = DateTime.MinValue;
            return false;
        }

        public bool TryGetUploadHardStop(out int remainingSeconds, out DateTime hardStopUntilUtc, string? fileName = null, bool notifyBanner = false)
        {
            if (TryGetRemainingUploadHardStopSeconds(out remainingSeconds, out hardStopUntilUtc))
            {
                if (notifyBanner)
                {
                    NotifyFloodWaitBanner(remainingSeconds, isUploadStopped: true, fileName, isDownload: false, scope: FloodWaitScope.Upload);
                }
                return true;
            }
            return false;
        }

        private static void ThrowIfUploadHardStopped(string fileName)
        {
            if (TryGetRemainingUploadHardStopSeconds(out int remainingSec, out DateTime hardStopUntilUtc))
            {
                AppLogger.Warn("TelegramService", $"[Upload HardStop] Отправка '{fileName}' прекращена без обращения к Telegram: активен FLOOD_WAIT (осталось {remainingSec} сек, до {hardStopUntilUtc.ToLocalTime():HH:mm:ss}).");
                NotifyFloodWaitBanner(remainingSec, isUploadStopped: true, fileName, isDownload: false, scope: FloodWaitScope.Upload);
                throw new InvalidOperationException($"Отправка остановлена из-за FLOOD_WAIT Telegram (осталось {remainingSec} сек, до {hardStopUntilUtc.ToLocalTime():HH:mm:ss}).");
            }
        }

        private static bool TryGetRemainingForwardHardStopSeconds(out int remainingSeconds, out DateTime hardStopUntilUtc)
        {
            bool needCleanup = false;
            lock (_uploadPacingLock)
            {
                var now = DateTime.UtcNow;
                if (_forwardHardStopUntilUtc > now)
                {
                    remainingSeconds = Math.Max(1, (int)Math.Ceiling((_forwardHardStopUntilUtc - now).TotalSeconds));
                    hardStopUntilUtc = _forwardHardStopUntilUtc;
                    return true;
                }

                if (_forwardHardStopUntilUtc != DateTime.MinValue)
                {
                    _forwardHardStopUntilUtc = DateTime.MinValue;
                    needCleanup = true;
                }
            }

            if (needCleanup)
            {
                _activeInstance?.ClearPersistedFloodStateIfExpired();
            }

            remainingSeconds = 0;
            hardStopUntilUtc = DateTime.MinValue;
            return false;
        }

        public bool TryGetForwardHardStop(out int remainingSeconds, out DateTime hardStopUntilUtc, string? fileName = null, bool notifyBanner = false)
        {
            if (TryGetRemainingForwardHardStopSeconds(out remainingSeconds, out hardStopUntilUtc))
            {
                if (notifyBanner)
                {
                    NotifyFloodWaitBanner(remainingSeconds, isUploadStopped: true, fileName, isDownload: false, scope: FloodWaitScope.Forward);
                }
                return true;
            }
            return false;
        }

        private static void ThrowIfForwardHardStopped(string fileName)
        {
            if (TryGetRemainingForwardHardStopSeconds(out int remainingSec, out DateTime hardStopUntilUtc))
            {
                AppLogger.Warn("TelegramService", $"[Forward HardStop] Виртуальное копирование '{fileName}' прекращено без обращения к Telegram: активен FLOOD_WAIT пересылки (осталось {remainingSec} сек, до {hardStopUntilUtc.ToLocalTime():HH:mm:ss}).");
                NotifyFloodWaitBanner(remainingSec, isUploadStopped: true, fileName, isDownload: false, scope: FloodWaitScope.Forward);
                throw new InvalidOperationException($"Виртуальное копирование остановлено из-за FLOOD_WAIT пересылки Telegram (осталось {remainingSec} сек, до {hardStopUntilUtc.ToLocalTime():HH:mm:ss}).");
            }
        }

        private static void ResetUploadPacingIfIdle()
        {
            int previousDelay = 0;
            double idleMinutes = 0;
            bool reset = false;

            lock (_uploadPacingLock)
            {
                if (_uploadPacingDelayMs > 0 && _lastUploadActivityFinishedUtc != DateTime.MinValue)
                {
                    idleMinutes = (DateTime.UtcNow - _lastUploadActivityFinishedUtc).TotalMinutes;
                    if (idleMinutes >= UploadPacingIdleResetMinutes)
                    {
                        previousDelay = _uploadPacingDelayMs;
                        _uploadPacingDelayMs = 0;
                        _uploadCleanSendsSinceLastChange = 0;
                        _uploadDecayIntervalSeconds = UploadPacingBaseDecayIntervalSeconds;
                        _uploadLastPacingChangeUtc = DateTime.MinValue;
                        _uploadLastDecayAttemptUtc = DateTime.MinValue;
                        reset = true;
                    }
                }
            }

            if (reset)
            {
                AppLogger.Info("TelegramService", $"[Upload Pacing] Простой {idleMinutes:F1} мин (>= {UploadPacingIdleResetMinutes} мин) без отправки файлов: адаптивная пауза сброшена {previousDelay} -> 0 мс.");
            }
        }

        private static void MarkUploadActivityFinished()
        {
            lock (_uploadPacingLock)
            {
                _lastUploadActivityFinishedUtc = DateTime.UtcNow;
            }
        }

        private static void MarkUploadSendMessageCompleted()
        {
            lock (_uploadPacingLock)
            {
                _lastUploadSendMessageCompletedUtc = DateTime.UtcNow;
            }
        }

        private static async Task EnsureUploadMessagePacingAsync(CancellationToken cancellationToken = default)
        {
            int delayMs;
            DateTime lastCompletedUtc;
            lock (_uploadPacingLock)
            {
                delayMs = _uploadPacingDelayMs;
                lastCompletedUtc = _lastUploadSendMessageCompletedUtc;
            }

            int baselineRemainingMs = 0;
            if (lastCompletedUtc != DateTime.MinValue)
            {
                double elapsedMs = (DateTime.UtcNow - lastCompletedUtc).TotalMilliseconds;
                if (elapsedMs < UploadBaselinePostRpcIntervalMs)
                {
                    baselineRemainingMs = Math.Max(0, UploadBaselinePostRpcIntervalMs - (int)Math.Floor(elapsedMs));
                }
            }

            int totalDelayMs = baselineRemainingMs + delayMs;
            if (totalDelayMs > 0)
            {
                await Task.Delay(totalDelayMs, cancellationToken);
            }
        }

        private static void RegisterUploadFloodWait(int waitSeconds, string source, string? fileName = null)
        {
            int previousDelay;
            int updatedDelay;
            int previousInterval;
            int updatedInterval;
            bool wasDeduplicated;
            bool touchedBoundary = false;
            bool triggeredHardStop = false;
            DateTime hardStopUntilLocal = DateTime.MinValue;

            lock (_uploadPacingLock)
            {
                var now = DateTime.UtcNow;
                _uploadCleanSendsSinceLastChange = 0;
                previousInterval = _uploadDecayIntervalSeconds;
                updatedInterval = _uploadDecayIntervalSeconds;

                var candidateFloodUntil = now.AddSeconds(Math.Max(1, waitSeconds));
                bool isSameActiveFlood = now < _uploadActiveFloodUntilUtc &&
                                         candidateFloodUntil <= _uploadActiveFloodUntilUtc.AddSeconds(2);

                if (candidateFloodUntil > _uploadActiveFloodUntilUtc)
                {
                    _uploadActiveFloodUntilUtc = candidateFloodUntil;
                }

                if (waitSeconds > UploadHardStopThresholdSeconds)
                {
                    if (candidateFloodUntil > _uploadHardStopUntilUtc)
                    {
                        _uploadHardStopUntilUtc = candidateFloodUntil;
                    }
                    triggeredHardStop = true;
                    hardStopUntilLocal = _uploadHardStopUntilUtc.ToLocalTime();
                }

                if (isSameActiveFlood || (now - _lastUploadFloodDetectedUtc).TotalMilliseconds < UploadFloodDedupWindowMs)
                {
                    wasDeduplicated = true;
                    previousDelay = _uploadPacingDelayMs;
                    updatedDelay = _uploadPacingDelayMs;
                }
                else
                {
                    wasDeduplicated = false;
                    _lastUploadFloodDetectedUtc = now;
                    _uploadLastPacingChangeUtc = now;
                    previousDelay = _uploadPacingDelayMs;
                    updatedDelay = previousDelay == 0
                        ? UploadPacingInitialFloodDelayMs
                        : (previousDelay < UploadPacingSecondFloodDelayMs
                            ? UploadPacingSecondFloodDelayMs
                            : Math.Min(UploadPacingMaxDelayMs, previousDelay + UploadPacingStepMs));
                    _uploadPacingDelayMs = updatedDelay;

                    // Анти-пила: если флуд вернулся в пределах окна после недавнего снижения — удваиваем интервал отката (90 -> 180 -> 300 сек)
                    if (_uploadLastDecayAttemptUtc != DateTime.MinValue &&
                        (now - _uploadLastDecayAttemptUtc).TotalSeconds <= _uploadDecayIntervalSeconds)
                    {
                        updatedInterval = Math.Min(UploadPacingMaxDecayIntervalSeconds, _uploadDecayIntervalSeconds * 2);
                        _uploadDecayIntervalSeconds = updatedInterval;
                        _uploadLastDecayAttemptUtc = DateTime.MinValue;
                        touchedBoundary = updatedInterval != previousInterval;
                    }
                }
            }

            if (!wasDeduplicated)
            {
                var preSyncNow = DateTime.UtcNow;
                var preSyncState = _writeFixedWindow.ExportState(preSyncNow);
                int preSyncTotal = GetWriteHourlyStats(preSyncNow, out _, out int preSyncSend, out int preSyncEdit, out DateTime? preSyncResetUtc);
                string preSyncStartText = preSyncState.WindowStartUtc.HasValue
                    ? preSyncState.WindowStartUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "не запущено";
                string preSyncResetText = preSyncResetUtc.HasValue
                    ? preSyncResetUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "—";

                string boundaryNote = touchedBoundary
                    ? $" Интервал снижения увеличен: {previousInterval} -> {updatedInterval} сек."
                    : string.Empty;
                string hardStopNote = triggeredHardStop
                    ? $" Отправка приостановлена до {hardStopUntilLocal:HH:mm:ss}."
                    : string.Empty;
                AppLogger.Warn("TelegramService", $"[Upload Pacing] Зафиксирован FLOOD_WAIT_{waitSeconds} ({waitSeconds} сек, источник: {source}). Адаптивная пауза отправки увеличена: {previousDelay} -> {updatedDelay} мс.{boundaryNote}{hardStopNote}");
                AppLogger.Info("TelegramService", $"[Rate Counter] На момент FLOOD_WAIT_{waitSeconds} ({source}): Send+Edit={preSyncTotal}/{HourlyRateReferenceLimit} (Send={preSyncSend}, Edit={preSyncEdit}, старт окна {preSyncStartText}, сброс в {preSyncResetText}).");
            }

            if (waitSeconds >= FloodSyncThresholdSeconds)
            {
                _writeFixedWindow.SyncWithServerFloodWait(DateTime.UtcNow, waitSeconds);
                PersistRateStateIfNeeded(force: true);
            }

            bool effectiveUploadStopped = waitSeconds > UploadHardStopThresholdSeconds || TryGetRemainingUploadHardStopSeconds(out _, out _);
            string? effectiveBannerFile = fileName ?? _activeUploadFileName;
            RecordFloodStateAndPersist(waitSeconds, effectiveUploadStopped, effectiveBannerFile, isDownload: false, scope: FloodWaitScope.Upload);
            NotifyFloodWaitBanner(waitSeconds, isUploadStopped: effectiveUploadStopped, effectiveBannerFile, isDownload: false, scope: FloodWaitScope.Upload);
        }

        private static void RegisterUploadChunkFloodWait(int waitSeconds, string source, string? fileName = null, bool isPremiumWait = false)
        {
            if (waitSeconds <= 0) return;

            bool shouldLog;
            int currentPacingDelay;
            DateTime floodUntilLocal;

            lock (_uploadPacingLock)
            {
                var now = DateTime.UtcNow;
                var candidateFloodUntil = now.AddSeconds(waitSeconds);
                bool isSameActiveFlood = now < _lastUploadChunkFloodUntilUtc &&
                                         candidateFloodUntil <= _lastUploadChunkFloodUntilUtc.AddSeconds(2);

                if (candidateFloodUntil > _lastUploadChunkFloodUntilUtc)
                {
                    _lastUploadChunkFloodUntilUtc = candidateFloodUntil;
                }

                // Обычный чанковый FLOOD_WAIT удерживает очередь подписей; FLOOD_PREMIUM_WAIT полностью изолирован от лимитов/пауз.
                if (!isPremiumWait && candidateFloodUntil > _uploadActiveFloodUntilUtc)
                {
                    _uploadActiveFloodUntilUtc = candidateFloodUntil;
                }

                floodUntilLocal = candidateFloodUntil.ToLocalTime();

                shouldLog = !isSameActiveFlood && (now - _lastUploadChunkFloodLoggedUtc).TotalMilliseconds >= UploadFloodDedupWindowMs;
                if (shouldLog)
                {
                    _lastUploadChunkFloodLoggedUtc = now;
                }
                currentPacingDelay = _uploadPacingDelayMs;
            }

            if (shouldLog)
            {
                string floodName = isPremiumWait ? $"FLOOD_PREMIUM_WAIT_{waitSeconds}" : $"FLOOD_WAIT_{waitSeconds}";
                AppLogger.Warn("TelegramService", $"[Upload Chunk FloodWait] Зафиксирован {floodName} ({waitSeconds} сек, источник: {source}) при передаче частей файла (WTelegramClient ждёт автоматически до {floodUntilLocal:HH:mm:ss}); адаптивная пауза SendMessageAsync ({currentPacingDelay} мс) не изменена.");
            }

            string? effectiveBannerFile = fileName ?? _activeUploadFileName;
            RecordFloodStateAndPersist(waitSeconds, isUploadStopped: false, effectiveBannerFile, isDownload: false, scope: FloodWaitScope.Upload, isPremiumWait: isPremiumWait);
            NotifyFloodWaitBanner(waitSeconds, isUploadStopped: false, effectiveBannerFile, isDownload: false, scope: FloodWaitScope.Upload, isPremiumWait: isPremiumWait);
        }

        public static void RegisterDownloadChunkFloodWait(int waitSeconds, string source, string? fileName = null, bool isPremiumWait = false)
        {
            if (waitSeconds <= 0) return;

            bool shouldLog;
            DateTime floodUntilLocal;

            lock (_uploadPacingLock)
            {
                var now = DateTime.UtcNow;
                var candidateFloodUntil = now.AddSeconds(waitSeconds);
                bool isSameActiveFlood = now < _lastDownloadChunkFloodUntilUtc &&
                                         candidateFloodUntil <= _lastDownloadChunkFloodUntilUtc.AddSeconds(2);

                if (candidateFloodUntil > _lastDownloadChunkFloodUntilUtc)
                {
                    _lastDownloadChunkFloodUntilUtc = candidateFloodUntil;
                }
                floodUntilLocal = _lastDownloadChunkFloodUntilUtc.ToLocalTime();

                shouldLog = !isSameActiveFlood && (now - _lastDownloadChunkFloodLoggedUtc).TotalMilliseconds >= UploadFloodDedupWindowMs;
                if (shouldLog)
                {
                    _lastDownloadChunkFloodLoggedUtc = now;
                }
            }

            if (shouldLog)
            {
                string floodName = isPremiumWait ? $"FLOOD_PREMIUM_WAIT_{waitSeconds}" : $"FLOOD_WAIT_{waitSeconds}";
                int dlChunks = GetDownloadHourlyStats(DateTime.UtcNow, out DateTime? dlResetUtc);
                string dlResetText = dlResetUtc.HasValue ? $", сброс в {dlResetUtc.Value.ToLocalTime():HH:mm:ss}" : string.Empty;
                AppLogger.Warn("TelegramService", $"[Download Chunk FloodWait] Зафиксирован {floodName} ({waitSeconds} сек, источник: {source}) при скачивании частей файла (ожидание до {floodUntilLocal:HH:mm:ss}; глобальный пейсинг не изменён). Счётчик Download (без лимита): {dlChunks} чанков{dlResetText}.");
            }

            if (_activeInstance?.IsAuthorized == true)
            {
                RecordFloodStateAndPersist(waitSeconds, isUploadStopped: false, fileName: fileName, isDownload: true, scope: FloodWaitScope.Download, isPremiumWait: isPremiumWait);
                NotifyFloodWaitBanner(waitSeconds, isUploadStopped: false, fileName: fileName, isDownload: true, scope: FloodWaitScope.Download, isPremiumWait: isPremiumWait);
            }
        }

        private static void RegisterForwardFloodWait(int waitSeconds, string source, string? fileName = null, bool allowHardStop = true)
        {
            if (waitSeconds <= 0) return;

            var now = DateTime.UtcNow;
            var waitUntil = now.AddSeconds(waitSeconds);
            bool triggeredHardStop = allowHardStop && waitSeconds > UploadHardStopThresholdSeconds;
            bool shouldLog;
            int prevPerMsgMs = Volatile.Read(ref _forwardPerMessageDelayMs);
            int updatedPerMsgMs = prevPerMsgMs;

            if (waitUntil > _forwardFloodWaitUntilUtc)
            {
                _forwardFloodWaitUntilUtc = waitUntil;
            }

            _lastForwardFloodDetectedForDecayUtc = now;
            // Задержка 165 мс/сообщ. фиксирована на время замера лимитов и не повышается при FLOOD_WAIT.

            var nextAllowedAfterFlood = waitUntil.AddMilliseconds(500);
            _forwardPacingLock.Wait();
            try
            {
                if (nextAllowedAfterFlood > _nextForwardAllowedSendUtc)
                {
                    _nextForwardAllowedSendUtc = nextAllowedAfterFlood;
                }
            }
            finally
            {
                _forwardPacingLock.Release();
            }

            lock (_uploadPacingLock)
            {
                if (triggeredHardStop && waitUntil > _forwardHardStopUntilUtc)
                {
                    _forwardHardStopUntilUtc = waitUntil;
                }

                shouldLog = (now - _lastForwardFloodDetectedUtc).TotalMilliseconds >= UploadFloodDedupWindowMs;
                if (shouldLog)
                {
                    _lastForwardFloodDetectedUtc = now;
                }
            }

            if (shouldLog)
            {
                var preSyncState = _forwardFixedWindow.ExportState(now);
                int preSyncTotal = GetForwardHourlyStats(now, out DateTime? preSyncResetUtc);
                string preSyncStartText = preSyncState.WindowStartUtc.HasValue
                    ? preSyncState.WindowStartUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "не запущено";
                string preSyncResetText = preSyncResetUtc.HasValue
                    ? preSyncResetUtc.Value.ToLocalTime().ToString("HH:mm:ss")
                    : "—";
                AppLogger.Info("TelegramService", $"[Rate Counter] На момент Forward FLOOD_WAIT_{waitSeconds} ({source}): Forward={preSyncTotal}/{ForwardHourlyRateReferenceLimit} (старт окна {preSyncStartText}, сброс в {preSyncResetText}).");
            }

            if (waitSeconds >= FloodSyncThresholdSeconds)
            {
                _forwardFixedWindow.SyncWithServerFloodWait(now, waitSeconds);
                PersistRateStateIfNeeded(force: true);
            }

            bool effectiveForwardStopped = allowHardStop && (triggeredHardStop || TryGetRemainingForwardHardStopSeconds(out _, out _));
            if (shouldLog)
            {
                string stopNote = effectiveForwardStopped
                    ? $" Виртуальное копирование приостановлено до {waitUntil.ToLocalTime():HH:mm:ss}."
                    : $" Фоновая пересылка на авто-паузе до {waitUntil.ToLocalTime():HH:mm:ss}.";
                string pacingNote = updatedPerMsgMs != prevPerMsgMs
                    ? $" Пауза между сообщениями пачки увеличена: {prevPerMsgMs} -> {updatedPerMsgMs} мс/ф."
                    : string.Empty;
                AppLogger.Warn("TelegramService", $"[Forward FloodWait] Зафиксирован FLOOD_WAIT_{waitSeconds} ({waitSeconds} сек, источник: {source}).{stopNote}{pacingNote} Обычная отправка и очередь продолжат работу.");
            }

            string? effectiveBannerFile = !string.IsNullOrWhiteSpace(fileName) ? fileName : _activeForwardFileName;
            RecordFloodStateAndPersist(waitSeconds, effectiveForwardStopped, effectiveBannerFile, isDownload: false, scope: FloodWaitScope.Forward);
            NotifyFloodWaitBanner(waitSeconds, isUploadStopped: effectiveForwardStopped, effectiveBannerFile, isDownload: false, scope: FloodWaitScope.Forward);
        }

        private static void NotifyUploadMessageSucceeded()
        {
            int previousDelay = 0;
            int updatedDelay = 0;
            int currentInterval = 0;
            double cleanElapsedSeconds = 0;
            bool decayed = false;

            lock (_uploadPacingLock)
            {
                if (_uploadPacingDelayMs <= 0)
                {
                    _uploadCleanSendsSinceLastChange = 0;
                    _uploadLastPacingChangeUtc = DateTime.MinValue;
                    _uploadLastDecayAttemptUtc = DateTime.MinValue;
                    _uploadDecayIntervalSeconds = UploadPacingBaseDecayIntervalSeconds;
                    return;
                }

                var now = DateTime.UtcNow;
                _uploadCleanSendsSinceLastChange++;

                if (_uploadLastPacingChangeUtc == DateTime.MinValue)
                {
                    _uploadLastPacingChangeUtc = now;
                    return;
                }

                cleanElapsedSeconds = (now - _uploadLastPacingChangeUtc).TotalSeconds;
                if (cleanElapsedSeconds >= _uploadDecayIntervalSeconds && _uploadCleanSendsSinceLastChange >= 1)
                {
                    previousDelay = _uploadPacingDelayMs;
                    updatedDelay = Math.Max(0, _uploadPacingDelayMs - UploadPacingDecayStepMs);
                    currentInterval = _uploadDecayIntervalSeconds;
                    _uploadPacingDelayMs = updatedDelay;
                    _uploadLastPacingChangeUtc = now;
                    _uploadCleanSendsSinceLastChange = 0;

                    if (updatedDelay == 0)
                    {
                        _uploadLastDecayAttemptUtc = DateTime.MinValue;
                        _uploadDecayIntervalSeconds = UploadPacingBaseDecayIntervalSeconds;
                    }
                    else
                    {
                        _uploadLastDecayAttemptUtc = now;
                    }

                    decayed = updatedDelay != previousDelay;
                }
            }

            if (decayed)
            {
                AppLogger.Info("TelegramService", $"[Upload Pacing] {cleanElapsedSeconds:F0} сек чистой отправки (порог {currentInterval} сек) без FLOOD_WAIT: адаптивная пауза снижена {previousDelay} -> {updatedDelay} мс.");
            }
        }


        /// <summary>
        /// Потоковая прямая загрузка файла в приватный канал-хранилище через WTelegramClient.
        /// Обеспечивает TCP Flow Control (обратное давление) для синхронизации шкалы прогресса в Проводнике Windows.
        /// Для аудио- и видеофайлов автоматически формирует InputMediaUploadedDocument с атрибутами стриминга (DocumentAttributeAudio / DocumentAttributeVideo) и обложкой (thumb).
        /// Возвращает реальный ID сообщения из Telegram, либо null если файл пустой.
        /// </summary>
        public async Task<FileUploadResult?> UploadFileAsync(
            Stream source, 
            string fileName, 
            long length = -1, 
            string? displayFileName = null, 
            string? caption = null,
            AudioMetadataResult? audioMeta = null,
            VideoMetadataResult? videoMeta = null,
            string? originalFilePath = null,
            long? targetChannelId = null,
            bool createGalleryPreview = false,
            bool enableCaptions = true,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _pendingUploadsCount);
            bool uploadSlotAcquired = false;
            bool trackedStreamingPipeUpload = false;
            bool didAttemptNetworkUpload = false;
            string effectiveFileName = !string.IsNullOrEmpty(displayFileName) ? displayFileName : fileName;
            string rawCaptionPath = !string.IsNullOrEmpty(caption) ? caption : effectiveFileName;
            string effectiveCaption = !enableCaptions
                ? string.Empty
                : (rawCaptionPath.StartsWith("🟢") || rawCaptionPath.StartsWith("🗑️")
                    ? rawCaptionPath
                    : NodeRepository.FormatTelegramCaption(rawCaptionPath, null, isLatest: true));

            long uploadTrackId = Interlocked.Increment(ref _nextUploadEntryId);
            var uploadEntry = new ActiveUploadEntry
            {
                FileName = effectiveFileName,
                FolderPath = ExtractFolderDisplayPath(rawCaptionPath, originalFilePath),
                TotalBytes = length > 0 ? length : 0,
                IsActive = false
            };
            _activeUploads[uploadTrackId] = uploadEntry;

            Stream uploadStream = source;
            string? tempFilePath = null;

            try
            {
                if (length < 0 || length > 1)
                {
                    ThrowIfUploadHardStopped(effectiveFileName);
                }

                await _uploadsPauseGate.WaitIfPausedAsync(cancellationToken);
                await _uploadSemaphore.WaitAsync(cancellationToken);
                uploadSlotAcquired = true;
                uploadEntry.IsActive = true;
                _activeUploadFileName = effectiveFileName;
                Interlocked.Increment(ref _activeUploadPipelineCount);
                if (source is StreamingPipeStream)
                {
                    trackedStreamingPipeUpload = true;
                    Interlocked.Increment(ref _activeStreamingPipeUploadsCount);
                }
                ResetUploadPacingIfIdle();

                cancellationToken.ThrowIfCancellationRequested();
                if (length < 0 || length > 1)
                {
                    ThrowIfUploadHardStopped(effectiveFileName);
                }
                await EnsureFloodWaitDelayAsync();

                if (_client == null || !IsAuthorized)
                    throw new InvalidOperationException("Клиент Telegram не подключен или не авторизован.");

                var peer = await GetStoragePeerAsync(targetChannelId);
                bool isGallery = createGalleryPreview && IsGalleryImage(effectiveFileName);

                // Если поток не поддерживает Seek (входящий сетевой поток WebDAV от Проводника)
                // или если это уже StreamingUploadStream (переданный после извлечения аудио-тегов)
                if (source is StreamingUploadStream existingStreaming)
                {
                    // Уже сквозной поток, регистрируем прогресс для TelegramService
                    uploadStream = source;
                }
                else if (!source.CanSeek)
                {
                    long actualLength = length > 0 ? length : GetStreamLengthSafe(source);

                    if (actualLength > 0 && !isGallery)
                    {
                        // Прямой сквозной стриминг с поддержкой обратного давления TCP (только если не картинка для галереи)
                        uploadStream = new StreamingUploadStream(
                            source,
                            actualLength,
                            prefixBuffer: null,
                            onProgress: null
                        );
                    }
                    else if (actualLength == 0)
                    {
                        // Пустой файл
                        uploadStream = new MemoryStream();
                    }
                    else
                    {
                        // Буферизация во временный файл: для потоков неизвестного размера, а также для картинок галереи (чтобы создать превью и отправить оригинал)
                        string subDir = Path.Combine(Path.GetTempPath(), "TGramFS_Buffer", Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(subDir);
                        tempFilePath = Path.Combine(subDir, effectiveFileName);
                        
                        AppLogger.Info("TelegramService", $"Буферизация изображения во временный файл: {tempFilePath}");
                        using (var fs = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            await source.CopyToAsync(fs, cancellationToken);
                        }
                        
                        uploadStream = new FileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    }
                }

                // Предотвращаем отправку файлов размером <= 1 байт в Telegram (защита от FILE_PART_0_MISSING и probe-запросов Total Commander / Проводника)
                if (uploadStream.Length <= 1)
                {
                    AppLogger.Info("TelegramService", $"Файл '{effectiveFileName}' пустой или является probe-запросом клиента ({uploadStream.Length} байт). Регистрация в БД без загрузки в Telegram.");
                    return null;
                }

                ThrowIfUploadHardStopped(effectiveFileName);
                long fileLength = uploadStream.Length;
                byte[]? galleryPhotoBytes = null;
                if (isGallery && fileLength > 1)
                {
                    if (!string.IsNullOrEmpty(originalFilePath) && File.Exists(originalFilePath))
                    {
                        galleryPhotoBytes = CreateOptimizedGalleryThumbnailFromFile(originalFilePath);
                    }
                    else if (uploadStream is not StreamingPipeStream && uploadStream is not StreamingUploadStream && uploadStream.CanSeek)
                    {
                        galleryPhotoBytes = CreateOptimizedGalleryThumbnail(uploadStream);
                        uploadStream.Seek(0, SeekOrigin.Begin);
                    }
                }

                int sendMessageMultiplier = (galleryPhotoBytes != null && galleryPhotoBytes.Length > 0) ? 2 : 1;
                await WaitForUploadPreventivePacingAsync(effectiveFileName, cancellationToken, sendMessageMultiplier);
                ThrowIfUploadHardStopped(effectiveFileName);
                didAttemptNetworkUpload = true;

                long maxPartSize = GetMaxUploadPartSize();
                if (fileLength > maxPartSize && !isGallery)
                {
                    return await UploadMultiPartFileAsync(
                        uploadStream,
                        effectiveFileName,
                        fileLength,
                        maxPartSize,
                        peer,
                        targetChannelId,
                        effectiveCaption,
                        rawCaptionPath,
                        audioMeta,
                        videoMeta,
                        enableCaptions,
                        uploadTrackId,
                        uploadEntry,
                        cancellationToken
                    );
                }

                AppLogger.Info("TelegramService", $"Прямая потоковая передача файла '{effectiveFileName}' ({fileLength} байт) в Telegram...");
                
                // Передаем прогресс-колбэк также в WTelegramClient для детального трекинга MTProto частей
                var inputFile = await _client.UploadFileAsync(
                    uploadStream, 
                    effectiveFileName, 
                    progress: (pos, total) =>
                    {
                        if (uploadEntry.IsStopped || cancellationToken.IsCancellationRequested)
                        {
                            return;
                        }
                        UpdateActiveUploadProgress(uploadTrackId, pos, total);
                        OnUploadProgress?.Invoke(effectiveFileName, pos, total);
                    }
                );

                AppLogger.Info("TelegramService", $"Файл '{effectiveFileName}' загружен в MTProto, финализация сообщения в канале" + (enableCaptions ? $" (подпись: '{effectiveCaption}')" : " (без подписи)") + "...");
                
                bool isAudio = AudioMetadataExtractor.IsAudioFile(effectiveFileName);
                bool isVideo = VideoMetadataExtractor.IsVideoFile(effectiveFileName);
                TL.Message? message = null;

                if (isAudio)
                {
                    string ext = Path.GetExtension(effectiveFileName).ToLowerInvariant();
                    string mimeType = ext switch
                    {
                        ".mp3" => "audio/mpeg",
                        ".flac" => "audio/flac",
                        ".m4a" => "audio/mp4",
                        ".ogg" => "audio/ogg",
                        ".wav" => "audio/x-wav",
                        ".aac" => "audio/aac",
                        ".opus" => "audio/opus",
                        ".wma" => "audio/x-ms-wma",
                        _ => "audio/mpeg"
                    };

                    string title = !string.IsNullOrWhiteSpace(audioMeta?.Title)
                        ? audioMeta.Title
                        : Path.GetFileNameWithoutExtension(effectiveFileName);
                    string? performer = !string.IsNullOrWhiteSpace(audioMeta?.Artist)
                        ? audioMeta.Artist
                        : null;
                    int duration = audioMeta?.DurationSeconds ?? 0;

                    var audioFlags = TL.DocumentAttributeAudio.Flags.has_title;
                    if (!string.IsNullOrEmpty(performer))
                    {
                        audioFlags |= TL.DocumentAttributeAudio.Flags.has_performer;
                    }

                    var audioAttr = new TL.DocumentAttributeAudio
                    {
                        duration = duration > 0 ? duration : 0,
                        title = title,
                        performer = performer ?? string.Empty,
                        flags = audioFlags
                    };

                    var fileNameAttr = new TL.DocumentAttributeFilename
                    {
                        file_name = effectiveFileName
                    };

                    var attributes = new TL.DocumentAttribute[] { fileNameAttr, audioAttr };

                    TL.InputFileBase? thumbFile = null;
                    if (audioMeta?.AlbumCover != null && audioMeta.AlbumCover.Length > 0)
                    {
                        try
                        {
                            using var thumbMs = new MemoryStream(audioMeta.AlbumCover, false);
                            thumbFile = await _client.UploadFileAsync(thumbMs, "thumb.jpg");
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("TelegramService", $"Не удалось загрузить обложку альбома для '{effectiveFileName}': {ex.Message}");
                        }
                    }

                    var mediaDoc = new TL.InputMediaUploadedDocument(inputFile, mimeType, attributes);
                    if (thumbFile != null)
                    {
                        mediaDoc.thumb = thumbFile;
                        mediaDoc.flags |= TL.InputMediaUploadedDocument.Flags.has_thumb;
                    }

                    (message, peer) = await SendUploadMediaMessageWithRetryAsync(
                        peer,
                        targetChannelId,
                        effectiveCaption,
                        mediaDoc,
                        effectiveFileName,
                        cancellationToken: cancellationToken);
                }
                else if (isVideo)
                {
                    string mimeType = VideoMetadataExtractor.GetVideoMimeType(effectiveFileName);
                    int duration = videoMeta?.DurationSeconds ?? 0;
                    int width = (videoMeta != null && videoMeta.Width > 0) ? videoMeta.Width : 1280;
                    int height = (videoMeta != null && videoMeta.Height > 0) ? videoMeta.Height : 720;

                    var videoFlags = TL.DocumentAttributeVideo.Flags.supports_streaming;
                    var videoAttr = new TL.DocumentAttributeVideo
                    {
                        duration = duration,
                        w = width,
                        h = height,
                        flags = videoFlags
                    };

                    var fileNameAttr = new TL.DocumentAttributeFilename
                    {
                        file_name = effectiveFileName
                    };

                    var attributes = new TL.DocumentAttribute[] { fileNameAttr, videoAttr };

                    TL.InputFileBase? thumbFile = null;
                    if (videoMeta?.Thumbnail != null && videoMeta.Thumbnail.Length > 0)
                    {
                        try
                        {
                            using var thumbMs = new MemoryStream(videoMeta.Thumbnail, false);
                            thumbFile = await _client.UploadFileAsync(thumbMs, "thumb.jpg");
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("TelegramService", $"Не удалось загрузить обложку видео для '{effectiveFileName}': {ex.Message}");
                        }
                    }

                    var mediaDoc = new TL.InputMediaUploadedDocument(inputFile, mimeType, attributes);
                    if (thumbFile != null)
                    {
                        mediaDoc.thumb = thumbFile;
                        mediaDoc.flags |= TL.InputMediaUploadedDocument.Flags.has_thumb;
                    }

                    (message, peer) = await SendUploadMediaMessageWithRetryAsync(
                        peer,
                        targetChannelId,
                        effectiveCaption,
                        mediaDoc,
                        effectiveFileName,
                        cancellationToken: cancellationToken);
                }
                else
                {
                    TL.Message? photoMessage = null;
                    string previewFileName = $"{Path.GetFileNameWithoutExtension(effectiveFileName)}_preview.jpg";
                    if (galleryPhotoBytes != null && galleryPhotoBytes.Length > 0)
                    {
                        try
                        {
                            using var photoMs = new MemoryStream(galleryPhotoBytes, false);
                            var photoInput = await _client.UploadFileAsync(photoMs, previewFileName);
                            var photoMedia = new TL.InputMediaUploadedPhoto { file = photoInput };
                            (photoMessage, peer) = await SendUploadMediaMessageWithRetryAsync(
                                peer,
                                targetChannelId,
                                effectiveCaption,
                                photoMedia,
                                previewFileName,
                                cancellationToken: cancellationToken);
                            AppLogger.Info("TelegramService", $"Фото-превью для галереи успешно опубликовано в Telegram (Message ID: {photoMessage.ID}, имя: '{previewFileName}').");
                        }
                        catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("TelegramService", $"Не удалось отправить фото-превью для галереи: {ex.Message}");
                        }
                    }

                    string mimeType = GetDocumentMimeType(effectiveFileName);
                    var fileNameAttr = new TL.DocumentAttributeFilename
                    {
                        file_name = effectiveFileName
                    };
                    var attributes = new TL.DocumentAttribute[] { fileNameAttr };
                    var mediaDoc = new TL.InputMediaUploadedDocument(inputFile, mimeType, attributes);

                    // Если размер файла больше 10 МБ, Telegram не создает серверное превью для документов - прикрепляем локально созданный thumb
                    if (galleryPhotoBytes != null && galleryPhotoBytes.Length > 0 && fileLength > 10 * 1024 * 1024)
                    {
                        try
                        {
                            using var thumbMs = new MemoryStream(galleryPhotoBytes, false);
                            var thumbFile = await _client.UploadFileAsync(thumbMs, previewFileName);
                            if (thumbFile != null)
                            {
                                mediaDoc.thumb = thumbFile;
                                mediaDoc.flags |= TL.InputMediaUploadedDocument.Flags.has_thumb;
                                AppLogger.Info("TelegramService", $"К документу >10 МБ '{effectiveFileName}' успешно прикреплена миниатюра (thumb).");
                            }
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Debug("TelegramService", $"Не удалось прикрепить thumb к документу >10 МБ: {ex.Message}");
                        }
                    }

                    int replyToId = photoMessage != null ? photoMessage.ID : 0;
                    string docCaption = photoMessage != null ? string.Empty : effectiveCaption;

                    (message, peer) = await SendUploadMediaMessageWithRetryAsync(
                        peer,
                        targetChannelId,
                        docCaption,
                        mediaDoc,
                        effectiveFileName,
                        replyToMsgId: replyToId,
                        cancellationToken: cancellationToken);

                    if (message != null)
                    {
                        long? uploadedDocSize = message.media is TL.MessageMediaDocument { document: TL.Document uploadedDoc } && uploadedDoc.size > 0
                            ? uploadedDoc.size
                            : null;
                        NotifyUploadMessageSucceeded();
                        AppLogger.Info("TelegramService", $"Файл '{effectiveFileName}' успешно сохранен в Telegram. Message ID: {message.ID}" + (photoMessage != null ? $", Preview ID: {photoMessage.ID}" : ""));
                        OnUploadCompleted?.Invoke(effectiveFileName);
                        return new FileUploadResult(message.ID, photoMessage?.ID, documentSize: uploadedDocSize);
                    }
                }

                if (message != null)
                {
                    long? uploadedDocSize = message.media is TL.MessageMediaDocument { document: TL.Document uploadedDoc } && uploadedDoc.size > 0
                        ? uploadedDoc.size
                        : null;
                    NotifyUploadMessageSucceeded();
                    AppLogger.Info("TelegramService", $"Файл '{effectiveFileName}' успешно сохранен в Telegram. Message ID: {message.ID}");
                    OnUploadCompleted?.Invoke(effectiveFileName);
                    return new FileUploadResult(message.ID, documentSize: uploadedDocSize);
                }

                NotifyUploadMessageSucceeded();
                AppLogger.Warn("TelegramService", "Сообщение отправлено, но ID не определен, возвращаем 1.");
                OnUploadCompleted?.Invoke(effectiveFileName);
                return new FileUploadResult(1);
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                uploadEntry.IsStopped = true;
                if (IsPremiumFloodException(rpcEx))
                {
                    RegisterUploadChunkFloodWait(rpcEx.X, $"отправка '{effectiveFileName}'", effectiveFileName, isPremiumWait: true);
                    AppLogger.Error("TelegramService", $"Получен FLOOD_PREMIUM_WAIT_{rpcEx.X} ({rpcEx.X} сек) при отправке файла '{effectiveFileName}' в Telegram.", rpcEx);
                }
                else
                {
                    RegisterUploadFloodWait(rpcEx.X, $"отправка '{effectiveFileName}'", effectiveFileName);
                    AppLogger.Error("TelegramService", $"Получен FLOOD_WAIT_{rpcEx.X} ({rpcEx.X} сек) при отправке файла '{effectiveFileName}' в Telegram.", rpcEx);
                }
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is ObjectDisposedException || cancellationToken.IsCancellationRequested || (ex is IOException ioEx && ioEx.Message.Contains("отменен")))
            {
                uploadEntry.IsStopped = true;
                AppLogger.Info("TelegramService", $"Загрузка файла '{effectiveFileName}' в Telegram отменена пользователем.");
                TriggerUploadCanceled(effectiveFileName);
                return null;
            }
            finally
            {
                uploadEntry.IsStopped = true;
                if (tempFilePath != null)
                {
                    try { uploadStream.Dispose(); } catch { }
                    try 
                    { 
                        if (File.Exists(tempFilePath)) File.Delete(tempFilePath); 
                        string? parentDir = Path.GetDirectoryName(tempFilePath);
                        if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
                        {
                            Directory.Delete(parentDir, true);
                        }
                    } 
                    catch { }
                }
                else if (uploadStream != source)
                {
                    try { uploadStream.Dispose(); } catch { }
                }

                if (didAttemptNetworkUpload)
                {
                    MarkUploadActivityFinished();
                }
                _activeUploads.TryRemove(uploadTrackId, out _);
                if (trackedStreamingPipeUpload)
                {
                    Interlocked.Decrement(ref _activeStreamingPipeUploadsCount);
                }
                if (uploadSlotAcquired)
                {
                    Interlocked.Decrement(ref _activeUploadPipelineCount);
                    _activeUploadFileName = null;
                    _uploadSemaphore.Release();
                }
                Interlocked.Decrement(ref _pendingUploadsCount);
            }
        }

        /// <summary>
        /// Возвращает максимальный размер одной части файла в байтах.
        /// Если в настройках задан CustomMaxUploadPartSizeBytes, используется он.
        /// Иначе: 4000 МБ для Telegram Premium, 2000 МБ для обычных аккаунтов.
        /// </summary>
        public long GetMaxUploadPartSize()
        {
            if (_configManager?.CurrentSettings?.Server?.CustomMaxUploadPartSizeBytes is long customSize && customSize > 0)
            {
                return customSize;
            }
            bool isPremium = CurrentUser?.IsPremium ?? false;
            return (isPremium ? 4000L : 2000L) * 1048576L;
        }

        private async Task<(TL.Message Message, TL.InputPeer Peer)> SendUploadMediaMessageWithRetryAsync(
            TL.InputPeer peer,
            long? targetChannelId,
            string caption,
            TL.InputMedia media,
            string logFileName,
            int replyToMsgId = 0,
            CancellationToken cancellationToken = default)
        {
            const int maxServerRetries = 2;
            TL.InputPeer currentPeer = peer;
            bool peerRefreshed = false;

            for (int serverRetry = 0; ; )
            {
                cancellationToken.ThrowIfCancellationRequested();
                await EnsureUploadMessagePacingAsync(cancellationToken);
                try
                {
                    BeginUploadMessageRpc();
                    try
                    {
                        TL.Message sent = replyToMsgId > 0
                            ? await _client!.SendMessageAsync(currentPeer, caption, media, reply_to_msg_id: replyToMsgId)
                            : await _client!.SendMessageAsync(currentPeer, caption, media);
                        RecordSendHourlyRequest();
                        return (sent, currentPeer);
                    }
                    finally
                    {
                        MarkUploadSendMessageCompleted();
                        EndUploadMessageRpc();
                    }
                }
                catch (TL.RpcException rpcEx) when (!peerRefreshed && rpcEx.Code == 400 && (rpcEx.Message.Contains("CHANNEL_INVALID") || rpcEx.Message.Contains("CHANNEL_PRIVATE")))
                {
                    peerRefreshed = true;
                    AppLogger.Warn("TelegramService", "Канал недоступен по сохраненному хэшу. Сброс хэша и повторный поиск...");
                    InvalidateStoragePeer();
                    currentPeer = await GetStoragePeerAsync(targetChannelId);
                }
                catch (TL.RpcException rpcEx) when (rpcEx.Code == 500 && serverRetry < maxServerRetries)
                {
                    serverRetry++;
                    int backoffMs = serverRetry == 1 ? 500 : 1000;
                    AppLogger.Warn("TelegramService", $"[Upload Retry] Сервер Telegram вернул {rpcEx.Code} ({rpcEx.Message}) при отправке '{logFileName}'. Повторная попытка {serverRetry}/{maxServerRetries} через {backoffMs} мс...");
                    await Task.Delay(backoffMs, cancellationToken);
                }
            }
        }

        private async Task<FileUploadResult?> UploadMultiPartFileAsync(
            Stream uploadStream,
            string effectiveFileName,
            long fileLength,
            long maxPartSize,
            TL.InputPeer peer,
            long? targetChannelId,
            string effectiveCaption,
            string rawCaptionPath,
            AudioMetadataResult? audioMeta,
            VideoMetadataResult? videoMeta,
            bool enableCaptions = true,
            long uploadTrackId = 0,
            ActiveUploadEntry? uploadEntry = null,
            CancellationToken cancellationToken = default)
        {
            int partCount = (int)Math.Ceiling((double)fileLength / maxPartSize);
            AppLogger.Info("TelegramService", $"[BigFile Chunking] Запуск нарезки и загрузки крупного файла '{effectiveFileName}' ({fileLength:N0} байт / {fileLength / (1024.0 * 1024.0 * 1024.0):F2} ГБ). Всего частей: {partCount}, лимит части: {maxPartSize / (1024.0 * 1024.0):F0} МБ.");

            var parts = new List<Models.NodePart>();
            int masterMessageId = 0;
            long channelId = targetChannelId ?? (peer is TL.InputPeerChannel ipc ? ipc.channel_id : 0);

            try
            {
                for (int i = 0; i < partCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfUploadHardStopped(effectiveFileName);
                    await EnsureFloodWaitDelayAsync();
                    if (i > 0)
                    {
                        await _uploadsPauseGate.WaitIfPausedAsync(cancellationToken);
                        await WaitForUploadPreventivePacingAsync(effectiveFileName, cancellationToken);
                        ThrowIfUploadHardStopped(effectiveFileName);
                    }

                    long currentPartLength = (i == partCount - 1)
                        ? (fileLength - ((long)i * maxPartSize))
                        : maxPartSize;

                    long partStartGlobal = (long)i * maxPartSize;
                    int partDisplayNum = i + 1;

                    string partFileName = (i == 0)
                        ? effectiveFileName
                        : $"{effectiveFileName}.{partDisplayNum:D3}";

                    AppLogger.Info("TelegramService", $"[BigFile Chunking] Загрузка части {partDisplayNum}/{partCount} ('{partFileName}', {currentPartLength:N0} байт, смещение {partStartGlobal:N0})...");

                    using var boundedStream = new BoundedStream(
                        uploadStream,
                        currentPartLength
                    );

                    var inputFile = await _client!.UploadFileAsync(
                        boundedStream,
                        partFileName,
                        progress: (partPos, partTotal) =>
                        {
                            if (uploadEntry?.IsStopped == true || cancellationToken.IsCancellationRequested)
                            {
                                return;
                            }
                            long globalPos = partStartGlobal + partPos;
                            UpdateActiveUploadProgress(uploadTrackId, globalPos, fileLength);
                            OnUploadProgress?.Invoke(effectiveFileName, globalPos, fileLength);
                        }
                    );

                    string mimeType = GetDocumentMimeType(effectiveFileName);
                    var fileNameAttr = new TL.DocumentAttributeFilename { file_name = partFileName };
                    var attributes = new TL.DocumentAttribute[] { fileNameAttr };

                    TL.InputFileBase? thumbFile = null;
                    if (i == 0)
                    {
                        if (videoMeta?.Thumbnail != null && videoMeta.Thumbnail.Length > 0)
                        {
                            try
                            {
                                using var thumbMs = new MemoryStream(videoMeta.Thumbnail, false);
                                thumbFile = await _client.UploadFileAsync(thumbMs, "thumb.jpg");
                            }
                            catch { }
                        }
                        else if (audioMeta?.AlbumCover != null && audioMeta.AlbumCover.Length > 0)
                        {
                            try
                            {
                                using var thumbMs = new MemoryStream(audioMeta.AlbumCover, false);
                                thumbFile = await _client.UploadFileAsync(thumbMs, "thumb.jpg");
                            }
                            catch { }
                        }
                    }

                    var mediaDoc = new TL.InputMediaUploadedDocument(inputFile, mimeType, attributes);
                    if (thumbFile != null)
                    {
                        mediaDoc.thumb = thumbFile;
                        mediaDoc.flags |= TL.InputMediaUploadedDocument.Flags.has_thumb;
                    }

                    string partCaption;
                    TL.Message? message;

                    if (i == 0)
                    {
                        double totalGb = (double)fileLength / (1024.0 * 1024.0 * 1024.0);
                        string masterCaptionPath = $"{rawCaptionPath} [Часть 1 из {partCount}, total={totalGb:F2} ГБ]";
                        partCaption = enableCaptions
                            ? NodeRepository.FormatTelegramCaption(masterCaptionPath, null, isLatest: true)
                            : string.Empty;

                        (message, peer) = await SendUploadMediaMessageWithRetryAsync(
                            peer,
                            targetChannelId,
                            partCaption,
                            mediaDoc,
                            partFileName,
                            cancellationToken: cancellationToken);

                        masterMessageId = message.ID;
                        AppLogger.Info("TelegramService", $"[BigFile Chunking] Заглавная Часть 1/{partCount} успешно отправлена в канал (Message ID: {masterMessageId}).");
                    }
                    else
                    {
                        string childCaptionPath = $"{rawCaptionPath} [Часть {partDisplayNum} из {partCount}]";
                        partCaption = enableCaptions ? $"↳ {childCaptionPath}" : string.Empty;

                        (message, peer) = await SendUploadMediaMessageWithRetryAsync(
                            peer,
                            targetChannelId,
                            partCaption,
                            mediaDoc,
                            partFileName,
                            replyToMsgId: masterMessageId,
                            cancellationToken: cancellationToken);

                        AppLogger.Info("TelegramService", $"[BigFile Chunking] Дочерняя Часть {partDisplayNum}/{partCount} успешно отправлена в канал (Message ID: {message.ID}, ReplyTo: {masterMessageId}).");
                    }

                    parts.Add(new Models.NodePart(0, i, currentPartLength, message.ID, channelId));
                }

                NotifyUploadMessageSucceeded();
                AppLogger.Info("TelegramService", $"[BigFile Chunking] Все {parts.Count} частей для '{effectiveFileName}' успешно загружены в Telegram!");
                OnUploadCompleted?.Invoke(effectiveFileName);
                return new FileUploadResult(masterMessageId, null, parts);
            }
            catch (Exception ex)
            {
                if (uploadEntry != null) uploadEntry.IsStopped = true;
                bool isCancellation = ex is OperationCanceledException ||
                                      ex is ObjectDisposedException ||
                                      cancellationToken.IsCancellationRequested ||
                                      (ex is IOException ioEx && ioEx.Message.Contains("отменен"));

                int floodDelayForCleanupSeconds = 0;
                if (isCancellation)
                {
                    AppLogger.Info("TelegramService", $"[BigFile Chunking] Загрузка файла '{effectiveFileName}' отменена пользователем. Очистка загруженных частей...");
                    TriggerUploadCanceled(effectiveFileName);
                }
                else if (ex is TL.RpcException rpcEx && rpcEx.Code == 420)
                {
                    if (IsPremiumFloodException(rpcEx))
                    {
                        RegisterUploadChunkFloodWait(rpcEx.X, $"отправка многотомного файла '{effectiveFileName}'", effectiveFileName, isPremiumWait: true);
                        AppLogger.Error("TelegramService", $"[BigFile Chunking] Получен FLOOD_PREMIUM_WAIT_{rpcEx.X} ({rpcEx.X} сек) при отправке части файла '{effectiveFileName}'. Очистка загруженных частей...", ex);
                    }
                    else
                    {
                        RegisterUploadFloodWait(rpcEx.X, $"отправка многотомного файла '{effectiveFileName}'", effectiveFileName);
                        if (rpcEx.X > UploadHardStopThresholdSeconds)
                        {
                            floodDelayForCleanupSeconds = rpcEx.X + 1;
                        }
                        AppLogger.Error("TelegramService", $"[BigFile Chunking] Получен FLOOD_WAIT_{rpcEx.X} ({rpcEx.X} сек) при отправке части файла '{effectiveFileName}'. Очистка загруженных частей...", ex);
                    }
                }
                else
                {
                    AppLogger.Error("TelegramService", $"[BigFile Chunking] Ошибка загрузки части файла '{effectiveFileName}': {ex.Message}. Очистка загруженных частей...", ex);
                }

                if (parts.Count > 0)
                {
                    var msgIdsToDelete = parts.Select(p => p.TgMessageId).ToArray();
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (floodDelayForCleanupSeconds > 0)
                            {
                                await Task.Delay(TimeSpan.FromSeconds(floodDelayForCleanupSeconds));
                            }
                            if (_client != null)
                            {
                                var storagePeer = await GetStoragePeerAsync(targetChannelId);
                                if (storagePeer is TL.InputPeerChannel ipc)
                                {
                                    await _client.Channels_DeleteMessages(new TL.InputChannel(ipc.channel_id, ipc.access_hash), msgIdsToDelete);
                                    RecordDeleteHourlyRequest(msgIdsToDelete.Length);
                                }
                            }
                        }
                        catch (Exception delEx)
                        {
                            AppLogger.Warn("TelegramService", $"Не удалось удалить незавершенные части файла: {delEx.Message}");
                        }
                    });
                }

                if (isCancellation)
                {
                    return null;
                }
                throw;
            }
        }

        /// <summary>
        /// Разрешает peer приватного канала для резервных копий базы данных.
        /// Источник правды — база данных (таблица telegram_channels, channel_type = 'backup').
        /// Если канал уже сохранен в базе, возвращает его мгновенно по channel_id и access_hash.
        /// Если канала в базе нет, создает новый приватный broadcast-канал и сохраняет в базу.
        /// Поиск по всем диалогам не выполняется.
        /// </summary>
        public async Task<TL.InputPeer> GetBackupStoragePeerAsync(string? specificTitle = null)
        {
            if (_client == null || !IsAuthorized)
                throw new InvalidOperationException("Клиент Telegram не подключен или не авторизован.");

            // 1. Проверяем в базе данных (единый источник правды)
            var backupChannel = _repository?.GetBackupChannel();
            if (backupChannel != null && backupChannel.ChannelId != 0 && backupChannel.AccessHash != 0)
            {
                // Если передано новое желаемое название и оно отличается от сохраненного — синхронизируем в Telegram и базе
                if (!string.IsNullOrWhiteSpace(specificTitle))
                {
                    string desiredTitle = specificTitle.Trim();
                    if (desiredTitle.Length > 128) desiredTitle = desiredTitle.Substring(0, 128);

                    if (!string.Equals(backupChannel.Title, desiredTitle, StringComparison.Ordinal))
                    {
                        try
                        {
                            await EditChannelTitleAsync(backupChannel.ChannelId, desiredTitle);
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("TelegramService", $"Не удалось синхронизировать заголовок бэкап-канала ID {backupChannel.ChannelId}: {ex.Message}");
                        }
                    }
                }

                return new TL.InputPeerChannel(backupChannel.ChannelId, backupChannel.AccessHash);
            }

            string targetTitle = !string.IsNullOrWhiteSpace(specificTitle) 
                ? specificTitle.Trim() 
                : "TGramFS DB Backups";

            // 2. Если в базе нет — создаем новый приватный канал
            AppLogger.Info("TelegramService", $"Канал резервных копий не найден в базе данных. Создание нового приватного канала '{targetTitle}'...");
            var createReq = new TL.Methods.Channels_CreateChannel
            {
                flags = TL.Methods.Channels_CreateChannel.Flags.broadcast,
                title = targetTitle,
                about = "Автоматические резервные копии базы данных TGramFS Drive"
            };

            TL.UpdatesBase createdUpdates;
            BeginBackgroundRpc();
            try
            {
                createdUpdates = await _client.Invoke(createReq);
            }
            finally
            {
                EndBackgroundRpc();
            }
            if (createdUpdates is TL.Updates updates)
            {
                foreach (var chat in updates.chats.Values)
                {
                    if (chat is TL.Channel newCh)
                    {
                        var account = _repository?.GetActiveTelegramAccount();
                        if (account != null && _repository != null)
                        {
                            _repository.SaveOrUpdateBackupChannel(account.Id, newCh.ID, newCh.access_hash, newCh.Title);
                        }
                        AppLogger.Info("TelegramService", $"Создан новый канал резервных копий: '{newCh.Title}' (ID: {newCh.ID}) и сохранен в базу данных.");
                        await TrySetDefaultChannelPhotoAsync(newCh);
                        await TrySyncChannelToTelegramFolderInBackgroundAsync();
                        return newCh.ToInputPeer();
                    }
                }
            }

            throw new InvalidOperationException($"Не удалось создать канал резервных копий '{targetTitle}'.");
        }

        /// <summary>
        /// Загружает файл резервной копии базы данных в канал резервных копий Telegram.
        /// </summary>
        public async Task<(int MessageId, long ChannelId)> UploadBackupDocumentAsync(
            Stream fileStream,
            string fileName,
            string caption,
            string? backupChannelTitle = null)
        {
            if (TryGetRemainingUploadHardStopSeconds(out int hardStopRemainingSec, out DateTime hardStopUntilUtc))
            {
                AppLogger.Warn("TelegramService", $"[Backup] Выгрузка резервной копии '{fileName}' отложена без обращения к Telegram: активен FLOOD_WAIT отправки (осталось {hardStopRemainingSec} сек, до {hardStopUntilUtc.ToLocalTime():HH:mm:ss}).");
                throw new InvalidOperationException($"Выгрузка бэкапа отложена из-за FLOOD_WAIT Telegram (осталось {hardStopRemainingSec} сек, до {hardStopUntilUtc.ToLocalTime():HH:mm:ss}).");
            }

            await EnsureBackgroundFloodWaitDelayAsync();
            if (_client == null || !IsAuthorized)
            {
                throw new InvalidOperationException("Клиент Telegram не подключен или не авторизован.");
            }

            BeginBackgroundRpc();
            try
            {
                var peer = await GetBackupStoragePeerAsync(backupChannelTitle);
                long resolvedChannelId = peer is TL.InputPeerChannel ipc ? ipc.channel_id : 0;

                AppLogger.Info("TelegramService", $"Загрузка резервной копии '{fileName}' в Telegram (канал ID: {resolvedChannelId})...");

                var inputFile = await _client.UploadFileAsync(fileStream, fileName);
                var fileNameAttr = new TL.DocumentAttributeFilename { file_name = fileName };
                var attributes = new TL.DocumentAttribute[] { fileNameAttr };
                string mimeType = fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    ? "application/zip"
                    : "application/x-sqlite3";
                var mediaDoc = new TL.InputMediaUploadedDocument(inputFile, mimeType, attributes);

                TL.Message message;
                const int maxServerRetries = 2;
                for (int serverRetry = 0; ; )
                {
                    try
                    {
                        message = await _client.SendMessageAsync(peer, caption, mediaDoc);
                        RecordSendHourlyRequest();
                        break;
                    }
                    catch (TL.RpcException rpcEx) when (rpcEx.Code == 500 && serverRetry < maxServerRetries)
                    {
                        serverRetry++;
                        int backoffMs = serverRetry == 1 ? 500 : 1000;
                        AppLogger.Warn("TelegramService", $"[Backup Retry] Сервер Telegram вернул {rpcEx.Code} ({rpcEx.Message}) при отправке '{fileName}'. Повторная попытка {serverRetry}/{maxServerRetries} через {backoffMs} мс...");
                        await Task.Delay(backoffMs);
                    }
                }

                AppLogger.Info("TelegramService", $"Резервная копия '{fileName}' успешно загружена в Telegram. Message ID: {message.ID}");

                return (message.ID, resolvedChannelId);
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                TriggerBackgroundFloodWait(rpcEx.X, $"резервное копирование '{fileName}'");
                AppLogger.Warn("TelegramService", $"[Backup] Получен FLOOD_WAIT_{rpcEx.X} ({rpcEx.X} сек) при отправке резервной копии '{fileName}'.");
                throw;
            }
            finally
            {
                EndBackgroundRpc();
            }
        }

        /// <summary>
        /// Выполняет поиск последнего сообщения с резервной копией базы данных в канале резервных копий Telegram.
        /// </summary>
        public async Task<(int MessageId, TL.Document Document, string Caption, DateTime Date, long Size, string FileName)?> GetLatestBackupDocumentAsync(string? backupChannelTitle = null)
        {
            await EnsureBackgroundFloodWaitDelayAsync();
            if (_client == null || !IsAuthorized)
            {
                AppLogger.Warn("TelegramService", "Поиск бэкапа отменен: клиент Telegram не подключен или не авторизован.");
                throw new InvalidOperationException("Клиент Telegram не подключен или не авторизован.");
            }

            BeginBackgroundRpc();
            try
            {
                AppLogger.Info("TelegramService", "Запрос к Telegram: поиск последней резервной копии базы данных...");
                var peer = await GetBackupStoragePeerAsync(backupChannelTitle);
                long resolvedChannelId = peer is TL.InputPeerChannel ipc ? ipc.channel_id : 0;

                var messagesBase = await _client.Messages_GetHistory(peer, limit: 20);
                TL.MessageBase[] messages = messagesBase switch
                {
                    TL.Messages_ChannelMessages cm => cm.messages,
                    TL.Messages_Messages mm => mm.messages,
                    _ => Array.Empty<TL.MessageBase>()
                };

                AppLogger.Debug("TelegramService", $"Получено сообщений из канала бэкапов (ID: {resolvedChannelId}): {messages.Length}. Проверка файлов...");

                foreach (var msgBase in messages)
                {
                    if (msgBase is TL.Message msg && msg.media is TL.MessageMediaDocument mediaDoc && mediaDoc.document is TL.Document doc)
                    {
                        string fileName = "";
                        var fnAttr = doc.attributes?.OfType<TL.DocumentAttributeFilename>().FirstOrDefault();
                        if (fnAttr != null)
                        {
                            fileName = fnAttr.file_name;
                        }

                        bool isDbBackup = !string.IsNullOrEmpty(fileName)
                            && fileName.StartsWith("base_", StringComparison.OrdinalIgnoreCase)
                            && (fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
                                || fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

                        if (isDbBackup)
                        {
                            AppLogger.Info("TelegramService", $"Найден файл бэкапа базы в Telegram: Message #{msg.ID}, '{fileName}', {doc.size / 1024.0:F1} КБ, дата: {msg.Date.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                            return (msg.ID, doc, msg.message ?? "", msg.Date, doc.size, fileName);
                        }
                    }
                }

                AppLogger.Info("TelegramService", "В последних 20 сообщениях канала бэкапов файл резервной копии (base_*.db / base_*.zip) не найден.");
                return null;
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                TriggerBackgroundFloodWait(rpcEx.X, "поиск резервной копии");
                throw;
            }
            finally
            {
                EndBackgroundRpc();
            }
        }

        /// <summary>
        /// Скачивает документ резервной копии базы данных из Telegram в целевой поток.
        /// </summary>
        public async Task DownloadBackupDocumentAsync(TL.Document document, Stream outputStream, Action<long, long>? progressCallback = null)
        {
            await EnsureBackgroundFloodWaitDelayAsync();
            if (_client == null || !IsAuthorized)
            {
                throw new InvalidOperationException("Клиент Telegram не подключен или не авторизован.");
            }

            BeginBackgroundRpc();
            try
            {
                AppLogger.Info("TelegramService", $"Скачивание резервной копии базы данных ({document.size / (1024.0 * 1024.0):F2} МБ)...");
                await _client.DownloadFileAsync(document, outputStream, progress: (current, total) =>
                {
                    progressCallback?.Invoke(current, total);
                });
                AppLogger.Info("TelegramService", "Скачивание резервной копии базы данных успешно завершено.");
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                TriggerBackgroundFloodWait(rpcEx.X, "скачивание резервной копии");
                throw;
            }
            finally
            {
                EndBackgroundRpc();
            }
        }

        /// <summary>
        /// Обновляет текстовую подпись (Caption) у существующего сообщения в Telegram (например, при переименовании из .tmp)
        /// </summary>
        public async Task UpdateMessageCaptionAsync(int messageId, string newCaption, long? channelId = null)
        {
            if (_client == null || !IsAuthorized || messageId <= 1) return;

            try
            {
                var peer = await GetStoragePeerAsync(channelId);
                var editReq = new TL.Methods.Messages_EditMessage
                {
                    flags = TL.Methods.Messages_EditMessage.Flags.has_message,
                    peer = peer,
                    id = messageId,
                    message = newCaption
                };

                BeginCaptionRpc();
                try
                {
                    await _client.Invoke(editReq);
                    RecordCaptionHourlyRequest();
                }
                finally
                {
                    EndCaptionRpc();
                }
                AppLogger.Info("TelegramService", $"Подпись сообщения #{messageId} в Telegram успешно обновлена на: '{newCaption}'.");
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 400 && rpcEx.Message.Contains("MESSAGE_NOT_MODIFIED"))
            {
                AppLogger.Debug("TelegramService", $"Подпись сообщения #{messageId} уже актуальна в Telegram ({newCaption}).");
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420) // FLOOD_WAIT_X
            {
                TriggerCaptionFloodWait(rpcEx.X, $"сообщение #{messageId}");
                throw;
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 400 && (rpcEx.Message.Contains("MESSAGE_ID_INVALID") || rpcEx.Message.Contains("CHAT_ADMIN_REQUIRED")))
            {
                // Сообщение удалено или нет прав — логируем и не прерываем очередь
                AppLogger.Warn("TelegramService", $"Невозможно обновить подпись сообщения #{messageId} (ошибка Telegram: {rpcEx.Message}). Запись будет пропущена.");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TelegramService", $"Не удалось обновить подпись сообщения #{messageId} в Telegram: {ex.Message}");
            }
        }

        /// <summary>
        /// Мгновенно копирует (форвардит) файл в Telegram без повторной передачи байтов контента.
        /// Работает как внутри одного канала (дублирование медиа на серверах Telegram), так и между разными каналами.
        /// Поддерживает многосоставные файлы (> 2 ГБ / 4 ГБ): форвардит все связанные части (node_parts) и возвращает новый список частей.
        /// </summary>
        public async Task<FileUploadResult?> ForwardFileAsync(
            int sourceMessageId,
            int? sourcePreviewMessageId = null,
            long? sourceChannelId = null,
            long? targetChannelId = null,
            string? newCaption = null,
            int targetNodeId = 0,
            List<Models.NodePart>? sourceParts = null,
            bool includePreview = true,
            bool enableCaptions = true,
            CancellationToken cancellationToken = default,
            string? displayFileName = null)
        {
            if (_client == null || !IsAuthorized || sourceMessageId <= 0)
            {
                AppLogger.Warn("TelegramService", "[ForwardFileAsync] Клиент Telegram не подключен или некорректный ID сообщения.");
                return null;
            }

            string forwardFileLabel = !string.IsNullOrWhiteSpace(displayFileName)
                ? displayFileName
                : (!string.IsNullOrWhiteSpace(newCaption) ? Path.GetFileName(newCaption.Trim()) : $"msg #{sourceMessageId}");

            TL.InputPeer? targetPeer = null;
            var forwardedMsgIds = new List<int>();

            void ScheduleForwardedCleanup()
            {
                if (forwardedMsgIds.Count == 0 || targetPeer == null) return;
                int[] idsToDelete = forwardedMsgIds.Where(id => id > 0).Distinct().ToArray();
                if (idsToDelete.Length == 0) return;
                bool isChannel = targetPeer is TL.InputPeerChannel;
                var cleanupPeer = targetPeer;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await DeleteBatchWithBisectAsync(cleanupPeer, isChannel, idsToDelete);
                    }
                    catch (Exception delEx)
                    {
                        AppLogger.Warn("TelegramService", $"[ForwardFileAsync] Не удалось очистить незавершенные пересланные сообщения [{string.Join(", ", idsToDelete)}]: {delEx.Message}");
                    }
                });
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfForwardHardStopped(forwardFileLabel);
                await EnsureForwardFloodWaitDelayAsync(cancellationToken);

                var sourcePeer = await GetStoragePeerAsync(sourceChannelId);
                targetPeer = await GetStoragePeerAsync(targetChannelId);
                long effectiveTargetChannelId = targetChannelId ?? (targetPeer is TL.InputPeerChannel tipc ? tipc.channel_id : 0);
                bool isCrossChannel = IsCrossChannelForward(sourcePeer, targetPeer);

                var fwdFlags = TL.Methods.Messages_ForwardMessages.Flags.drop_author;
                if (!enableCaptions)
                {
                    fwdFlags |= TL.Methods.Messages_ForwardMessages.Flags.drop_media_captions;
                }

                int? newPreviewId = null;
                int newMsgId = 0;

                // 1. Форвардим превью (если есть и включены фото-превью для целевой папки)
                if (includePreview && sourcePreviewMessageId.HasValue && sourcePreviewMessageId.Value > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        ThrowIfForwardHardStopped(forwardFileLabel);
                        await EnsureForwardFloodWaitDelayAsync(cancellationToken);
                        if (isCrossChannel)
                        {
                            await WaitForForwardQuotaCapIfNeededAsync(null, cancellationToken, notifyUi: true, fileLabel: forwardFileLabel);
                        }
                        await EnsureForwardPacingDelayAsync(cancellationToken);
                        ThrowIfForwardHardStopped(forwardFileLabel);

                        var fwdPreviewReq = new TL.Methods.Messages_ForwardMessages
                        {
                            from_peer = sourcePeer,
                            to_peer = targetPeer,
                            id = new int[] { sourcePreviewMessageId.Value },
                            random_id = new long[] { Random.Shared.NextInt64() },
                            flags = fwdFlags
                        };

                        _activeForwardFileName = forwardFileLabel;
                        BeginForwardRpc();
                        TL.UpdatesBase previewUpdates;
                        bool previewSucceeded = false;
                        try
                        {
                            previewUpdates = await _client.Invoke(fwdPreviewReq);
                            previewSucceeded = true;
                        }
                        finally
                        {
                            EndForwardRpc();
                            NotifyForwardRpcCompleted(1, previewSucceeded);
                        }
                        if (isCrossChannel)
                        {
                            RecordForwardHourlyRequest(1);
                        }
                        newPreviewId = ExtractMessageIdFromUpdates(previewUpdates);
                        if (newPreviewId.HasValue && newPreviewId.Value > 0)
                        {
                            forwardedMsgIds.Add(newPreviewId.Value);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (InvalidOperationException) when (TryGetRemainingForwardHardStopSeconds(out _, out _))
                    {
                        throw;
                    }
                    catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("TelegramService", $"[ForwardFileAsync] Не удалось переслать превью #{sourcePreviewMessageId}: {ex.Message}");
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfForwardHardStopped(forwardFileLabel);
                await EnsureForwardFloodWaitDelayAsync(cancellationToken);
                if (isCrossChannel)
                {
                    await WaitForForwardQuotaCapIfNeededAsync(null, cancellationToken, notifyUi: true, fileLabel: forwardFileLabel);
                }
                await EnsureForwardPacingDelayAsync(cancellationToken);
                ThrowIfForwardHardStopped(forwardFileLabel);

                // 2. Форвардим основной файл (мастер-сообщение)
                var fwdReq = new TL.Methods.Messages_ForwardMessages
                {
                    from_peer = sourcePeer,
                    to_peer = targetPeer,
                    id = new int[] { sourceMessageId },
                    random_id = new long[] { Random.Shared.NextInt64() },
                    flags = fwdFlags
                };

                _activeForwardFileName = forwardFileLabel;
                BeginForwardRpc();
                TL.UpdatesBase fwdUpdates;
                bool fwdSucceeded = false;
                try
                {
                    fwdUpdates = await _client.Invoke(fwdReq);
                    fwdSucceeded = true;
                }
                finally
                {
                    EndForwardRpc();
                    NotifyForwardRpcCompleted(1, fwdSucceeded);
                }
                if (isCrossChannel)
                {
                    RecordForwardHourlyRequest(1);
                }
                newMsgId = ExtractMessageIdFromUpdates(fwdUpdates);

                if (newMsgId <= 0)
                {
                    AppLogger.Warn("TelegramService", $"[ForwardFileAsync] Сообщение #{sourceMessageId} переслано, но не удалось извлечь новый MessageId.");
                    ScheduleForwardedCleanup();
                    return null;
                }

                forwardedMsgIds.Add(newMsgId);
                cancellationToken.ThrowIfCancellationRequested();

                AppLogger.Info("TelegramService", $"[ForwardFileAsync] Файл (Msg #{sourceMessageId}) успешно скопирован в Telegram! Новый Msg #{newMsgId}" +
                    (newPreviewId.HasValue ? $", превью #{newPreviewId}" : "") +
                    (sourceChannelId != targetChannelId ? $" (канал {sourceChannelId} -> {targetChannelId})" : " (в пределах канала)"));

                // 3. Проверяем, является ли файл составным (multi-part > 2 ГБ / 4 ГБ)
                var partsToForward = sourceParts ?? _repository?.GetNodePartsByMessageId(sourceMessageId, sourceChannelId);
                List<Models.NodePart>? newParts = null;

                if (partsToForward != null && partsToForward.Count > 1)
                {
                    AppLogger.Info("TelegramService", $"[ForwardFileAsync] Обнаружен составной файл ({partsToForward.Count} частей). Начинаем пересылку связанных частей...");
                    newParts = new List<Models.NodePart>();

                    // Первая часть (Part 0) привязана к master newMsgId
                    var firstPart = partsToForward.FirstOrDefault(p => p.PartIndex == 0);
                    newParts.Add(new Models.NodePart(
                        targetNodeId,
                        0,
                        firstPart?.PartSize ?? 0,
                        newMsgId,
                        effectiveTargetChannelId
                    ));

                    // Форвардим все остальные части (Part 1 .. N-1); сбой или отмена любой части прерывает всю операцию
                    foreach (var childPart in partsToForward.Where(p => p.PartIndex > 0).OrderBy(p => p.PartIndex))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ThrowIfForwardHardStopped(forwardFileLabel);
                        await EnsureForwardFloodWaitDelayAsync(cancellationToken);
                        if (isCrossChannel)
                        {
                            await WaitForForwardQuotaCapIfNeededAsync(null, cancellationToken, notifyUi: true, fileLabel: forwardFileLabel);
                        }
                        await EnsureForwardPacingDelayAsync(cancellationToken);
                        ThrowIfForwardHardStopped(forwardFileLabel);
                        cancellationToken.ThrowIfCancellationRequested();

                        var fwdChildReq = new TL.Methods.Messages_ForwardMessages
                        {
                            from_peer = sourcePeer,
                            to_peer = targetPeer,
                            id = new int[] { childPart.TgMessageId },
                            random_id = new long[] { Random.Shared.NextInt64() },
                            flags = fwdFlags
                        };

                        _activeForwardFileName = forwardFileLabel;
                        BeginForwardRpc();
                        TL.UpdatesBase childUpdates;
                        bool childSucceeded = false;
                        try
                        {
                            childUpdates = await _client.Invoke(fwdChildReq);
                            childSucceeded = true;
                        }
                        finally
                        {
                            EndForwardRpc();
                            NotifyForwardRpcCompleted(1, childSucceeded);
                        }
                        if (isCrossChannel)
                        {
                            RecordForwardHourlyRequest(1);
                        }
                        int childNewMsgId = ExtractMessageIdFromUpdates(childUpdates);

                        if (childNewMsgId <= 0)
                        {
                            AppLogger.Error("TelegramService", $"[ForwardFileAsync] Не удалось получить новый MessageId для дочерней части #{childPart.PartIndex} (исходный Msg #{childPart.TgMessageId}). Прерываем копирование составного файла и очищаем уже пересланные части.");
                            ScheduleForwardedCleanup();
                            return null;
                        }

                        forwardedMsgIds.Add(childNewMsgId);
                        newParts.Add(new Models.NodePart(
                            targetNodeId,
                            childPart.PartIndex,
                            childPart.PartSize,
                            childNewMsgId,
                            effectiveTargetChannelId
                        ));
                        AppLogger.Info("TelegramService", $"[ForwardFileAsync] Дочерняя часть #{childPart.PartIndex} (исходный Msg #{childPart.TgMessageId}) скопирована -> новый Msg #{childNewMsgId}.");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }

                // 4. Если задана новая подпись и подписи включены для целевой папки, планируем её обновление через очередь
                if (enableCaptions && !string.IsNullOrEmpty(newCaption))
                {
                    string effectiveCaption;
                    if (newParts != null && newParts.Count > 1)
                    {
                        long totalSize = newParts.Sum(p => p.PartSize);
                        double totalGb = (double)totalSize / (1024.0 * 1024.0 * 1024.0);
                        string captionWithPathAndPart = $"{newCaption} [Часть 1 из {newParts.Count}, total={totalGb:F2} ГБ]";
                        effectiveCaption = NodeRepository.FormatTelegramCaption(captionWithPathAndPart, newMsgId, isLatest: true);
                    }
                    else
                    {
                        effectiveCaption = newCaption.StartsWith("🟢") || newCaption.StartsWith("🗑️")
                            ? newCaption
                            : NodeRepository.FormatTelegramCaption(newCaption, newMsgId, isLatest: true);
                    }
                    _repository?.EnqueueCaptionUpdate(targetNodeId, newMsgId, effectiveCaption, effectiveTargetChannelId > 0 ? effectiveTargetChannelId : null);

                    if (newPreviewId.HasValue && newPreviewId.Value > 0)
                    {
                        string previewCaption = NodeRepository.FormatTelegramCaption(newCaption, newPreviewId.Value, isLatest: true);
                        _repository?.EnqueueCaptionUpdate(targetNodeId, newPreviewId.Value, previewCaption, effectiveTargetChannelId > 0 ? effectiveTargetChannelId : null);
                    }

                    if (newParts != null && newParts.Count > 1)
                    {
                        foreach (var childPart in newParts.Where(p => p.PartIndex > 0))
                        {
                            int partDisplayNum = childPart.PartIndex + 1;
                            string childCaption = $"↳ {newCaption} [Часть {partDisplayNum} из {newParts.Count}]\nID: {childPart.TgMessageId}";
                            _repository?.EnqueueCaptionUpdate(targetNodeId, childPart.TgMessageId, childCaption, effectiveTargetChannelId > 0 ? effectiveTargetChannelId : null);
                        }
                    }
                }

                return new FileUploadResult(newMsgId, newPreviewId, newParts);
            }
            catch (OperationCanceledException)
            {
                AppLogger.Info("TelegramService", $"[ForwardFileAsync] Пересылка сообщения #{sourceMessageId} отменена пользователем. Очистка пересланных частей...");
                ScheduleForwardedCleanup();
                return null;
            }
            catch (InvalidOperationException) when (TryGetRemainingForwardHardStopSeconds(out _, out _))
            {
                ScheduleForwardedCleanup();
                throw;
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420) // FLOOD_WAIT_X
            {
                RegisterForwardFloodWait(rpcEx.X, $"копирование '{forwardFileLabel}'", forwardFileLabel);
                AppLogger.Warn("TelegramService", $"[ForwardFileAsync] Получен FLOOD_WAIT_{rpcEx.X} ({rpcEx.X} сек) при пересылке '{forwardFileLabel}'.");
                ScheduleForwardedCleanup();
                throw;
            }
            catch (Exception ex)
            {
                AppLogger.Error("TelegramService", $"[ForwardFileAsync] Ошибка пересылки сообщения #{sourceMessageId}: {ex.Message}", ex);
                ScheduleForwardedCleanup();
                return null;
            }
            finally
            {
                if (string.Equals(_activeForwardFileName, forwardFileLabel, StringComparison.Ordinal))
                {
                    _activeForwardFileName = null;
                }
            }
        }

        private static int ExtractMessageIdFromUpdates(TL.UpdatesBase? updatesBase)
        {
            if (updatesBase == null) return 0;
            if (updatesBase is TL.Updates u && u.updates != null)
            {
                foreach (var update in u.updates)
                {
                    if (update is TL.UpdateNewMessage unm && unm.message is TL.Message m) return m.ID;
                    if (update is TL.UpdateNewChannelMessage uncm && uncm.message is TL.Message cm) return cm.ID;
                }
            }
            else if (updatesBase is TL.UpdatesCombined uc && uc.updates != null)
            {
                foreach (var update in uc.updates)
                {
                    if (update is TL.UpdateNewMessage unm && unm.message is TL.Message m) return m.ID;
                    if (update is TL.UpdateNewChannelMessage uncm && uncm.message is TL.Message cm) return cm.ID;
                }
            }
            return 0;
        }

        private long GetStreamLengthSafe(Stream stream)
        {
            try
            {
                return stream.Length;
            }
            catch
            {
                return -1;
            }
        }

        private static string GetDocumentMimeType(string fileName)
        {
            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            return ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                // .gif отправляем как обычный документ (application/octet-stream), чтобы не попадать в жёсткий антиспам-лимит Telegram для анимаций image/gif
                ".gif" => "application/octet-stream",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".svg" => "image/svg+xml",
                ".ico" => "image/x-icon",
                ".tif" or ".tiff" => "image/tiff",
                ".pdf" => "application/pdf",
                ".zip" => "application/zip",
                ".rar" => "application/x-rar-compressed",
                ".7z" => "application/x-7z-compressed",
                ".tar" => "application/x-tar",
                ".gz" => "application/gzip",
                ".txt" => "text/plain",
                ".json" => "application/json",
                ".xml" => "application/xml",
                ".html" or ".htm" => "text/html",
                _ => "application/octet-stream"
            };
        }

        public static bool IsGalleryImage(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp";
        }

        public static byte[]? CreateOptimizedGalleryThumbnailFromFile(string filePath, int maxW = 1920, int maxH = 1920)
        {
            try
            {
                if (!File.Exists(filePath)) return null;
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return CreateOptimizedGalleryThumbnail(fs, maxW, maxH);
            }
            catch (Exception ex)
            {
                AppLogger.Debug("TelegramService", $"Не удалось сформировать превью галереи из '{filePath}': {ex.Message}");
                return null;
            }
        }

        public static byte[]? CreateOptimizedGalleryThumbnail(Stream stream, int maxW = 1920, int maxH = 1920)
        {
            try
            {
                if (!stream.CanSeek) return null;
                long origin = stream.Position;
                stream.Seek(0, SeekOrigin.Begin);

                using var memStream = new MemoryStream();
                stream.CopyTo(memStream);
                stream.Seek(origin, SeekOrigin.Begin);
                memStream.Seek(0, SeekOrigin.Begin);

                using var originalBmp = System.Drawing.Image.FromStream(memStream, false, false);

                int origW = originalBmp.Width;
                int origH = originalBmp.Height;
                if (origW <= 0 || origH <= 0) return null;

                double ratioW = (double)maxW / origW;
                double ratioH = (double)maxH / origH;
                double ratio = Math.Min(ratioW, ratioH);
                if (ratio > 1.0) ratio = 1.0;

                int newW = Math.Max(1, (int)(origW * ratio));
                int newH = Math.Max(1, (int)(origH * ratio));

                using var resized = new System.Drawing.Bitmap(newW, newH);
                using (var g = System.Drawing.Graphics.FromImage(resized))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                    g.DrawImage(originalBmp, new System.Drawing.Rectangle(0, 0, newW, newH), 0, 0, origW, origH, System.Drawing.GraphicsUnit.Pixel);
                }

                using var outMs = new MemoryStream();
                var encoder = GetEncoder(System.Drawing.Imaging.ImageFormat.Jpeg);
                if (encoder != null)
                {
                    using var encoderParams = new System.Drawing.Imaging.EncoderParameters(1);
                    encoderParams.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
                    resized.Save(outMs, encoder, encoderParams);
                }
                else
                {
                    resized.Save(outMs, System.Drawing.Imaging.ImageFormat.Jpeg);
                }

                return outMs.ToArray();
            }
            catch (Exception ex)
            {
                AppLogger.Debug("TelegramService", $"Не удалось сформировать превью галереи: {ex.Message}");
                return null;
            }
        }

        private static System.Drawing.Imaging.ImageCodecInfo? GetEncoder(System.Drawing.Imaging.ImageFormat format)
        {
            var codecs = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders();
            foreach (var codec in codecs)
            {
                if (codec.FormatID == format.Guid)
                {
                    return codec;
                }
            }
            return null;
        }

        private long ResolveEffectiveChannelId(int messageId, long? channelId)
        {
            if (channelId.HasValue && channelId.Value != 0)
                return channelId.Value;

            if (messageId > 0 && _resolvedMessageChannelCache.TryGetValue(messageId, out long cachedChannelId) && cachedChannelId != 0)
                return cachedChannelId;

            long? dbChannelId = _repository?.GetChannelIdByTgMessageId(messageId);
            if (dbChannelId.HasValue && dbChannelId.Value != 0)
            {
                if (_resolvedMessageChannelCache.Count > 4096) _resolvedMessageChannelCache.Clear();
                if (messageId > 0) _resolvedMessageChannelCache[messageId] = dbChannelId.Value;
                return dbChannelId.Value;
            }

            var now = DateTime.UtcNow;
            long primaryId = _cachedPrimaryChannelId;
            if (primaryId == 0 || now >= _cachedPrimaryChannelExpiresUtc)
            {
                primaryId = _repository?.GetPrimaryTelegramChannel()?.ChannelId ?? 0L;
                _cachedPrimaryChannelId = primaryId;
                _cachedPrimaryChannelExpiresUtc = now.AddSeconds(60);
            }

            if (primaryId != 0 && messageId > 0)
            {
                if (_resolvedMessageChannelCache.Count > 4096) _resolvedMessageChannelCache.Clear();
                _resolvedMessageChannelCache[messageId] = primaryId;
            }

            return primaryId;
        }

        private async Task<TL.Document?> GetDocumentFromMessageAsync(int messageId, long? channelId = null, bool forceRefresh = false)
        {
            long effectiveChannelId = ResolveEffectiveChannelId(messageId, channelId);
            var cacheKey = (effectiveChannelId, messageId);

            if (!forceRefresh && _documentCache.TryGetValue(cacheKey, out var cached) && cached.expiresAt > DateTime.UtcNow)
            {
                return cached.document;
            }

            if (_client == null || !IsAuthorized)
            {
                bool reconnected = await EnsureConnectedAsync(20000);
                if (!reconnected || _client == null) return null;
            }

            long? peerChannelId = effectiveChannelId != 0 ? effectiveChannelId : (long?)null;
            var peer = await GetStoragePeerAsync(peerChannelId);
            TL.Messages_MessagesBase messagesBase;
            BeginDownloadRpc();
            try
            {
                messagesBase = await _client.GetMessages(peer, new TL.InputMessage[] { new TL.InputMessageID { id = messageId } });
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                if (IsPremiumFloodException(rpcEx))
                {
                    RegisterDownloadChunkFloodWait(rpcEx.X, "GetDocumentFromMessageAsync", fileName: null, isPremiumWait: true);
                }
                else
                {
                    TriggerDownloadFloodWait(rpcEx.X);
                }
                throw;
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 400 && (rpcEx.Message.Contains("CHANNEL_INVALID") || rpcEx.Message.Contains("CHANNEL_PRIVATE")))
            {
                AppLogger.Warn("TelegramService", "Канал недоступен по сохраненному хэшу. Сброс хэша и повторный поиск...");
                InvalidateStoragePeer();
                peer = await GetStoragePeerAsync(peerChannelId);
                messagesBase = await _client.GetMessages(peer, new TL.InputMessage[] { new TL.InputMessageID { id = messageId } });
            }
            catch (Exception ex) when (ex is SocketException || ex.InnerException is SocketException || ex is IOException || ex is TelegramNetworkException)
            {
                TriggerReactorReconnect("сбой сети при запросе дескриптора сообщения");
                throw new TelegramNetworkException($"Сбой сети при запросе документа ID {messageId}: {ex.Message}", ex);
            }
            finally
            {
                EndDownloadRpc();
            }
            
            TL.Document? document = null;
            if (messagesBase is TL.Messages_Messages messages && messages.messages.Length > 0)
            {
                var msg = messages.messages[0] as TL.Message;
                if (msg?.media is TL.MessageMediaDocument mediaDoc && mediaDoc.document is TL.Document doc)
                {
                    document = doc;
                }
            }
            else if (messagesBase is TL.Messages_ChannelMessages channelMessages && channelMessages.messages.Length > 0)
            {
                var msg = channelMessages.messages[0] as TL.Message;
                if (msg?.media is TL.MessageMediaDocument mediaDoc && mediaDoc.document is TL.Document doc)
                {
                    document = doc;
                }
            }

            if (document != null)
            {
                _documentCache[cacheKey] = (document, DateTime.UtcNow.AddMinutes(15));
            }
            else
            {
                // Негативный кэш: фиксируем отсутствие документа на 10 минут, предотвращая шквал повторных RPC-запросов и FLOOD_WAIT
                _documentCache[cacheKey] = (null, DateTime.UtcNow.AddMinutes(10));
                AppLogger.Warn("TelegramService", $"[GetDocumentFromMessageAsync] Медиа-документ для сообщения ID {messageId} (канал {effectiveChannelId}) не найден в Telegram. Сохранено в негативный кэш.");
            }

            return document;
        }

        private async Task ReadFromFileCacheAsync(string cacheFilePath, Stream destination, long offset, long length, int messageId)
        {
            using (var fs = new FileStream(cacheFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                long remaining = length;
                byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(131072);
                try
                {
                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(buffer.Length, remaining);
                        int read = await fs.ReadAsync(buffer, 0, toRead);
                        if (read <= 0) break;

                        await destination.WriteAsync(buffer, 0, read);
                        remaining -= read;
                    }
                    await destination.FlushAsync();
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("TelegramService", $"Клиент прервал чтение из кэша для сообщения {messageId}: {ex.Message}");
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }

        /// <summary>
        /// Потоковое скачивание файла напрямую из Telegram через MTProto Upload_GetFile.
        /// Поддерживает как обычные файлы, так и крупногабаритные составные файлы (> 2 ГБ / 4 ГБ) из таблицы node_parts.
        /// В режиме Pure RAM Mode качает данные 100% через ОЗУ (без файлов на диске), сохраняя чанки в динамический 128 МБ RAM-кэш.
        /// </summary>
        public async Task DownloadFileAsync(int messageId, Stream destination, long offset, long length, string fileName = "файл", long totalFileSize = -1, long? channelId = null, int? nodeId = null, string? fullVirtualPath = null, List<Models.NodePart>? explicitParts = null, string? callerProcess = null)
        {
            List<Models.NodePart>? parts = explicitParts;
            if (parts == null)
            {
                if (nodeId.HasValue && nodeId.Value > 0)
                {
                    parts = _repository?.GetNodeParts(nodeId.Value);
                }
                if ((parts == null || parts.Count == 0) && messageId > 0)
                {
                    parts = _repository?.GetNodePartsByMessageId(messageId, channelId);
                }
            }

            if (parts != null && parts.Count > 1)
            {
                await DownloadMultiPartFileAsync(parts, destination, offset, length, fileName, totalFileSize, channelId, fullVirtualPath, callerProcess);
                return;
            }

            await DownloadSingleDocumentSliceAsync(messageId, destination, offset, length, fileName, totalFileSize, channelId, nodeId, fullVirtualPath, callerProcess);
        }

        private static long PreviewContiguousReadBytes(FileReadSequence readSeq, long offset, long length)
        {
            if (length <= 0) return readSeq.MaxContiguousReadBytes;

            long newStart = offset;
            long newEnd = offset + length;
            var ranges = readSeq.ReadRanges;

            for (int i = 0; i < ranges.Count; i++)
            {
                var (s, e) = ranges[i];
                if (e < newStart) continue;
                if (s > newEnd) break;
                if (s < newStart) newStart = s;
                if (e > newEnd) newEnd = e;
            }

            long mergedLen = newEnd - newStart;
            return mergedLen > readSeq.MaxContiguousReadBytes ? mergedLen : readSeq.MaxContiguousReadBytes;
        }

        private static void RecordReadProgress(FileReadSequence readSeq, long offset, int length)
        {
            const int MaxReadRanges = 64;
            if (length <= 0) return;

            long newStart = offset;
            long newEnd = offset + length;
            var ranges = readSeq.ReadRanges;

            int insertIdx = 0;
            while (insertIdx < ranges.Count && ranges[insertIdx].end < newStart)
            {
                insertIdx++;
            }

            int removeEnd = insertIdx;
            while (removeEnd < ranges.Count && ranges[removeEnd].start <= newEnd)
            {
                if (ranges[removeEnd].start < newStart) newStart = ranges[removeEnd].start;
                if (ranges[removeEnd].end > newEnd) newEnd = ranges[removeEnd].end;
                removeEnd++;
            }

            int mergedCount = removeEnd - insertIdx;
            if (mergedCount == 0)
            {
                ranges.Insert(insertIdx, (newStart, newEnd));
            }
            else
            {
                ranges[insertIdx] = (newStart, newEnd);
                if (mergedCount > 1)
                {
                    ranges.RemoveRange(insertIdx + 1, mergedCount - 1);
                }
            }

            long mergedLen = newEnd - newStart;
            if (mergedLen > readSeq.MaxContiguousReadBytes)
            {
                readSeq.MaxContiguousReadBytes = mergedLen;
            }

            if (ranges.Count > MaxReadRanges)
            {
                int smallestIdx = -1;
                long smallestLen = long.MaxValue;
                for (int i = 0; i < ranges.Count; i++)
                {
                    if (i == insertIdx) continue;
                    long len = ranges[i].end - ranges[i].start;
                    if (len < smallestLen)
                    {
                        smallestLen = len;
                        smallestIdx = i;
                    }
                }
                if (smallestIdx >= 0)
                {
                    ranges.RemoveAt(smallestIdx);
                }
            }
        }

        private static bool TryAcquireRamInfoLog(FileReadSequence readSeq, long chunkIdx, long offset, int bytesSent, DateTime nowUtc, out int suppressedMicroReads)
        {
            const double DedupWindowMs = 1000.0;
            const int MaxRecentLoggedRanges = 512;

            bool sameChunk = chunkIdx == readSeq.LastLoggedChunkIndex;
            var rangeKey = (offset, bytesSent);
            bool isDuplicateWithinWindow = readSeq.RecentLoggedRanges.TryGetValue(rangeKey, out var lastRangeLogUtc) &&
                                           (nowUtc - lastRangeLogUtc).TotalMilliseconds < DedupWindowMs;
            bool isSmallRepeatedChunkRead = sameChunk &&
                                            bytesSent <= 4096 &&
                                            (nowUtc - readSeq.LastRamInfoLogUtc).TotalMilliseconds < DedupWindowMs;

            if (!isDuplicateWithinWindow && !isSmallRepeatedChunkRead)
            {
                suppressedMicroReads = readSeq.SuppressedMicroReads;
                readSeq.SuppressedMicroReads = 0;
                readSeq.LastLoggedChunkIndex = chunkIdx;
                readSeq.LastRamInfoLogUtc = nowUtc;

                if (readSeq.RecentLoggedRanges.Count >= MaxRecentLoggedRanges)
                {
                    List<(long offset, int length)>? expiredKeys = null;
                    foreach (var kv in readSeq.RecentLoggedRanges)
                    {
                        if ((nowUtc - kv.Value).TotalMilliseconds >= DedupWindowMs)
                        {
                            expiredKeys ??= new List<(long offset, int length)>();
                            expiredKeys.Add(kv.Key);
                        }
                    }

                    if (expiredKeys != null)
                    {
                        foreach (var key in expiredKeys)
                        {
                            readSeq.RecentLoggedRanges.Remove(key);
                        }
                    }

                    while (readSeq.RecentLoggedRanges.Count >= MaxRecentLoggedRanges)
                    {
                        (long offset, int length) oldestKey = default;
                        DateTime oldestUtc = DateTime.MaxValue;
                        bool found = false;
                        foreach (var kv in readSeq.RecentLoggedRanges)
                        {
                            if (!found || kv.Value < oldestUtc)
                            {
                                oldestUtc = kv.Value;
                                oldestKey = kv.Key;
                                found = true;
                            }
                        }
                        if (!found) break;
                        readSeq.RecentLoggedRanges.Remove(oldestKey);
                    }
                }

                readSeq.RecentLoggedRanges[rangeKey] = nowUtc;
                return true;
            }

            readSeq.SuppressedMicroReads++;
            suppressedMicroReads = 0;
            return false;
        }

        /// <summary>
        /// Синхронный fast-path чтения из оперативной памяти прямо в нативный буфер WinFsp без создания Stream/Task и SQLite-запросов.
        /// Возвращает false, если данных (или дескриптора документа) ещё нет в RAM, включён дисковый кэш или диапазон пересекает границу чанка.
        /// </summary>
        public bool TryReadFromMemoryCacheFast(
            int messageId,
            IntPtr destinationBuffer,
            long offset,
            int length,
            string fileName,
            long totalFileSize,
            long? channelId,
            string? fullVirtualPath,
            out uint bytesTransferred)
        {
            bytesTransferred = 0;
            if (length <= 0 || messageId <= 0 || destinationBuffer == IntPtr.Zero)
                return false;

            if (_currentSettings.Server.EnableDiskReadCache)
                return false;

            if (_client == null || !IsAuthorized)
                return false;

            var now = DateTime.UtcNow;
            if (_downloadFloodWaitUntilUtc > now || _sessionFloodWaitUntilUtc > now)
                return false;

            long effectiveChannelId = ResolveEffectiveChannelId(messageId, channelId);
            var fileKey = (effectiveChannelId, messageId);

            if (!_documentCache.TryGetValue(fileKey, out var cachedDoc) ||
                cachedDoc.expiresAt <= now ||
                cachedDoc.document == null)
            {
                return false;
            }

            if (!TryGetFromMemoryCache(effectiveChannelId, messageId, offset, out var ramCachedRaw, out var ramCachedOffset) ||
                ramCachedRaw == null)
            {
                return false;
            }

            int availableInChunk = ramCachedRaw.Length - ramCachedOffset;
            if (availableInChunk < length)
            {
                return false;
            }

            System.Runtime.InteropServices.Marshal.Copy(ramCachedRaw, ramCachedOffset, destinationBuffer, length);
            bytesTransferred = (uint)length;

            var document = cachedDoc.document;
            CheckDocumentSizeMismatch(effectiveChannelId, messageId, fileName, totalFileSize, document.size);
            long actualTotalSize = totalFileSize > 0 ? totalFileSize : (document.size > 0 ? document.size : offset + length);
            long currentChunkIdx = offset / 1048576;

            EnsureAuditCacheCapacity();

            int cacheTtlMinutes = _currentSettings.Server.ChunkMemoryCacheTtlMinutes;
            if (_networkAudits.TryGetValue(fileKey, out var existingAudit) && (now - existingAudit.LastActivityTime).TotalMinutes > cacheTtlMinutes)
            {
                _networkAudits.TryRemove(fileKey, out _);
            }

            if (!_networkAudits.TryGetValue(fileKey, out var audit))
            {
                audit = _networkAudits.GetOrAdd(fileKey, _ => new NetworkTransferAudit { FileName = fileName, FileSize = actualTotalSize, FullVirtualPath = fullVirtualPath });
            }
            if (audit.FileName != fileName) audit.FileName = fileName;
            if (!string.IsNullOrEmpty(fullVirtualPath) && string.IsNullOrEmpty(audit.FullVirtualPath)) audit.FullVirtualPath = fullVirtualPath;
            if (audit.FileSize != actualTotalSize) audit.FileSize = actualTotalSize;
            audit.TouchActivity();

            var logicalState = GetOrAddLogicalFileState(BuildLogicalFileKey(fullVirtualPath, null, effectiveChannelId, messageId), now, cacheTtlMinutes);

            if (!_fileReadSequences.TryGetValue(fileKey, out var readSeq))
            {
                readSeq = _fileReadSequences.GetOrAdd(fileKey, _ => new FileReadSequence());
            }
            bool isMetadataProbe;
            bool shouldLogInfo;
            int suppressedMicroReads;
            bool reachedActivationThreshold;

            lock (readSeq)
            {
                if ((now - readSeq.LastReadTime).TotalMinutes > cacheTtlMinutes)
                {
                    readSeq.SequentialCount = 0;
                    readSeq.ReadRanges.Clear();
                    readSeq.MaxContiguousReadBytes = 0;
                    readSeq.LastChunkIndex = -1;
                    readSeq.LastLoggedChunkIndex = -1;
                    readSeq.LastRamInfoLogUtc = DateTime.MinValue;
                    readSeq.SuppressedMicroReads = 0;
                    readSeq.RecentLoggedRanges.Clear();
                }

                if (readSeq.LastChunkIndex != -1 && (currentChunkIdx == readSeq.LastChunkIndex || currentChunkIdx == readSeq.LastChunkIndex + 1))
                {
                    if (currentChunkIdx == readSeq.LastChunkIndex + 1)
                    {
                        readSeq.SequentialCount++;
                    }
                }
                else
                {
                    readSeq.SequentialCount = 1;
                    readSeq.ReadRanges.Clear();
                    readSeq.MaxContiguousReadBytes = 0;
                    if (readSeq.LastChunkIndex != -1)
                    {
                        _workerPool?.CancelPendingChunksForFile(effectiveChannelId, messageId);
                    }
                }

                readSeq.LastChunkIndex = currentChunkIdx;
                readSeq.LastReadTime = now;

                long activationThresholdBytes = Math.Max(1, _currentSettings.Server.StreamingActivationThresholdMb) * 1048576L;
                RecordReadProgress(readSeq, offset, length);
                reachedActivationThreshold = readSeq.MaxContiguousReadBytes > activationThresholdBytes;
                isMetadataProbe = EvaluateIsMetadataProbe(readSeq.MaxContiguousReadBytes, audit, logicalState, activationThresholdBytes);
                shouldLogInfo = TryAcquireRamInfoLog(readSeq, currentChunkIdx, offset, length, now, out suppressedMicroReads);
            }

            if (offset == 0 && !isMetadataProbe && actualTotalSize > 1048576)
            {
                audit.ResetCompletion();
            }

            audit.AddRamBytes(length);
            bool allReceived = audit.MarkRangeReceived(offset, length);

            if (shouldLogInfo)
            {
                string suppressedTag = suppressedMicroReads > 0 ? $" (+{suppressedMicroReads} микро-чтений)" : string.Empty;
                AppLogger.Info("TelegramService", $"[Cache RAM] Точечное чтение из ОЗУ для '{fileName}' (ID {messageId}): Глобальный Чанк #{currentChunkIdx + 1} (смещение {offset:N0}, {length:N0} байт){suppressedTag}. {audit.ProgressSummary}.");
            }
            else if (AppLogger.EnableDebug)
            {
                AppLogger.Debug("TelegramService", $"[Cache RAM] Микро-чтение из ОЗУ для '{fileName}' (ID {messageId}): Глобальный Чанк #{currentChunkIdx + 1} (смещение {offset:N0}, {length:N0} байт).");
            }

            if (!isMetadataProbe && allReceived && audit.LogCompletionOnce())
            {
                OnDownloadCompleted?.Invoke(fileName);
            }

            if (!isMetadataProbe)
            {
                if (reachedActivationThreshold)
                {
                    audit.MarkStreamingStarted();
                }
                TriggerContinuousPrefetch(effectiveChannelId, messageId, document, fileName, actualTotalSize, offset, audit, fullVirtualPath);
            }

            return true;
        }

        private async Task DownloadMultiPartFileAsync(
            List<Models.NodePart> parts,
            Stream destination,
            long offset,
            long length,
            string fileName,
            long totalFileSize,
            long? channelId,
            string? fullVirtualPath = null,
            string? callerProcess = null)
        {
            var sortedParts = parts.OrderBy(p => p.PartIndex).ToList();
            long currentStart = 0;
            var ranges = new List<(Models.NodePart part, long start, long end, long size)>();
            foreach (var p in sortedParts)
            {
                long pSize = p.PartSize;
                ranges.Add((p, currentStart, currentStart + pSize, pSize));
                currentStart += pSize;
            }
            long aggregatedSize = currentStart;
            if (totalFileSize <= 0) totalFileSize = aggregatedSize;

            if (offset >= aggregatedSize)
            {
                return;
            }

            if (offset + length > aggregatedSize)
            {
                length = aggregatedSize - offset;
            }

            if (length <= 0) return;

            long requestedEnd = offset + length;

            foreach (var (p, pStart, pEnd, pSize) in ranges)
            {
                if (offset < pEnd && requestedEnd > pStart)
                {
                    long overlapStart = Math.Max(offset, pStart);
                    long overlapEnd = Math.Min(requestedEnd, pEnd);
                    long overlapLength = overlapEnd - overlapStart;

                    long localOffset = overlapStart - pStart;
                    long localTotalSize = pSize;
                    long partChannelId = p.TgChannelId > 0 ? p.TgChannelId : (channelId ?? 0);

                    string partDisplayName = $"{fileName} [Часть {p.PartIndex + 1}/{sortedParts.Count}]";
                    AppLogger.Debug("TelegramService", $"[MultiPart Read] Чтение диапазона [{overlapStart}..{overlapEnd}) ({overlapLength:N0} байт) из части {p.PartIndex + 1} (Msg ID {p.TgMessageId}, localOffset={localOffset}).");

                    await DownloadSingleDocumentSliceAsync(p.TgMessageId, destination, localOffset, overlapLength, partDisplayName, localTotalSize, partChannelId, p.NodeId, fullVirtualPath, callerProcess, logicalTotalSize: aggregatedSize, logicalFileName: fileName);
                }
            }
        }

        private async Task DownloadSingleDocumentSliceAsync(int messageId, Stream destination, long offset, long length, string fileName = "файл", long totalFileSize = -1, long? channelId = null, int? nodeId = null, string? fullVirtualPath = null, string? callerProcess = null, long logicalTotalSize = -1, string? logicalFileName = null)
        {
            await EnsureDownloadFloodWaitDelayAsync();

            if (_client == null || !IsAuthorized)
            {
                bool reconnected = await EnsureConnectedAsync(20000);
                if (!reconnected || _client == null || !IsAuthorized)
                    throw new TelegramNetworkException("Сеть Telegram недоступна (клиент не подключен или восстанавливает соединение).");
            }

            bool enableDiskCache = _configManager?.CurrentSettings?.Server?.EnableDiskReadCache ?? false;
            long effectiveChannelId = ResolveEffectiveChannelId(messageId, channelId);
            var fileKey = (effectiveChannelId, messageId);

            // 1. Если дисковый кэш включен и файл уже закэширован на диске полностью
            if (enableDiskCache)
            {
                string cacheDir = Path.Combine(Path.GetTempPath(), "TGramFS_ReadCache");
                Directory.CreateDirectory(cacheDir);
                string cacheFilePath = Path.Combine(cacheDir, $"{effectiveChannelId}_{messageId}.bin");

                if (File.Exists(cacheFilePath))
                {
                    await ReadFromFileCacheAsync(cacheFilePath, destination, offset, length, messageId);
                    return;
                }
            }

            // 2. Запрашиваем дескриптор документа
            var document = await GetDocumentFromMessageAsync(messageId, effectiveChannelId);
            if (document == null)
            {
                string reason = $"Не удалось найти медиа-документ для сообщения ID {messageId} (канал {effectiveChannelId}) в Telegram.";
                _repository?.HandleLostFileByMessageId(messageId, reason, nodeId, effectiveChannelId != 0 ? effectiveChannelId : (long?)null);
                throw new FileNotFoundException(reason);
            }

            CheckDocumentSizeMismatch(effectiveChannelId, messageId, fileName, totalFileSize, document.size);
            long actualTotalSize = totalFileSize > 0 ? totalFileSize : (document.size > 0 ? document.size : offset + length);
            if (document.size > 0 && actualTotalSize > document.size && offset >= document.size)
            {
                string msg = $"Запрос за пределами реального размера '{fileName}' (ID {messageId}): смещение {offset:N0} б >= в Telegram {document.size:N0} б (в БД {actualTotalSize:N0} б).";
                AppLogger.Warn("TelegramService", $"[MTProto] {msg}");
                NotifyFileReadError(effectiveChannelId, messageId, fileName, msg);
                throw new InvalidDataException(msg);
            }
            bool isSmallFile = actualTotalSize <= 1048576; // Файл меньше или равен 1 МБ
            long currentChunkIdx = offset / 1048576;
            long totalChunks = actualTotalSize > 0 ? (long)Math.Ceiling((double)actualTotalSize / 1048576.0) : 1;

            EnsureAuditCacheCapacity();

            int cacheTtlMinutes = _currentSettings.Server.ChunkMemoryCacheTtlMinutes;
            if (_networkAudits.TryGetValue(fileKey, out var existingAudit) && (DateTime.UtcNow - existingAudit.LastActivityTime).TotalMinutes > cacheTtlMinutes)
            {
                _networkAudits.TryRemove(fileKey, out _);
            }

            var audit = _networkAudits.GetOrAdd(fileKey, _ => new NetworkTransferAudit { FileName = fileName, FileSize = actualTotalSize, FullVirtualPath = fullVirtualPath });
            audit.FileName = fileName;
            if (!string.IsNullOrEmpty(fullVirtualPath)) audit.FullVirtualPath = fullVirtualPath;
            audit.FileSize = actualTotalSize;
            audit.TouchActivity();

            long effectiveLogicalTotalSize = logicalTotalSize > 0 ? logicalTotalSize : actualTotalSize;
            string metadataDisplayName = !string.IsNullOrEmpty(logicalFileName) ? logicalFileName : fileName;
            var logicalState = GetOrAddLogicalFileState(BuildLogicalFileKey(fullVirtualPath, nodeId, effectiveChannelId, messageId), DateTime.UtcNow, cacheTtlMinutes);

            var readSeq = _fileReadSequences.GetOrAdd(fileKey, _ => new FileReadSequence());
            long activationThresholdBytes = Math.Max(1, _currentSettings.Server.StreamingActivationThresholdMb) * 1048576L;
            bool isMetadataProbe;
            bool reachedActivationThreshold = false;
            lock (readSeq)
            {
                var now = DateTime.UtcNow;
                // Время жизни непрерывной сессии воспроизведения привязано к TTL кэша из настроек
                if ((now - readSeq.LastReadTime).TotalMinutes > cacheTtlMinutes)
                {
                    readSeq.SequentialCount = 0;
                    readSeq.ReadRanges.Clear();
                    readSeq.MaxContiguousReadBytes = 0;
                    readSeq.LastChunkIndex = -1;
                    readSeq.LastLoggedChunkIndex = -1;
                    readSeq.LastRamInfoLogUtc = DateTime.MinValue;
                    readSeq.SuppressedMicroReads = 0;
                    readSeq.RecentLoggedRanges.Clear();
                }

                if (readSeq.LastChunkIndex != -1 && (currentChunkIdx == readSeq.LastChunkIndex || currentChunkIdx == readSeq.LastChunkIndex + 1))
                {
                    if (currentChunkIdx == readSeq.LastChunkIndex + 1)
                    {
                        readSeq.SequentialCount++;
                    }
                }
                else
                {
                    // Перемотка (Seek) или новый старт: сбрасываем покрытые интервалы и отменяем старый префетч
                    readSeq.SequentialCount = 1;
                    readSeq.ReadRanges.Clear();
                    readSeq.MaxContiguousReadBytes = 0;
                    if (readSeq.LastChunkIndex != -1)
                    {
                        _workerPool?.CancelPendingChunksForFile(effectiveChannelId, messageId);
                    }
                }

                readSeq.LastChunkIndex = currentChunkIdx;
                readSeq.LastReadTime = now;
                long previewContiguous = PreviewContiguousReadBytes(readSeq, offset, length);
                reachedActivationThreshold = previewContiguous > activationThresholdBytes;
                isMetadataProbe = EvaluateIsMetadataProbe(previewContiguous, audit, logicalState, activationThresholdBytes);
            }

            if (offset == 0 && !isMetadataProbe && (audit.HasStreamingStarted || reachedActivationThreshold) && actualTotalSize > 1048576)
            {
                audit.ResetCompletion();
            }

            // Если дисковый кэш включен в настройках: скачиваем файл в дисковый кэш %TEMP%
            if (enableDiskCache && offset == 0 && !isMetadataProbe && (audit.HasStreamingStarted || reachedActivationThreshold) && actualTotalSize > 1048576)
            {
                string cacheDir = Path.Combine(Path.GetTempPath(), "TGramFS_ReadCache");
                Directory.CreateDirectory(cacheDir);
                string cacheFilePath = Path.Combine(cacheDir, $"{effectiveChannelId}_{messageId}.bin");

                var fileLock = _fileDownloadLocks.GetOrAdd(fileKey, _ => new SemaphoreSlim(1, 1));
                await fileLock.WaitAsync();
                try
                {
                    if (!File.Exists(cacheFilePath))
                    {
                        int diskWorkers = Math.Clamp(_currentSettings.Server.DownloadWorkerCount > 0 ? _currentSettings.Server.DownloadWorkerCount : 1, 1, 3);
                        AppLogger.Info("TelegramService", $"[Disk Cache Mode] Скачивание файла '{fileName}' (ID {messageId}, канал {effectiveChannelId}, {actualTotalSize:N0} байт) через {diskWorkers} воркеров в дисковый кэш...");
                        if (_workerPool == null) InitWorkerPool();
                        bool success = _workerPool != null && await _workerPool.DownloadFileAsync(
                            document,
                            cacheFilePath,
                            onProgress: (transferred, total) => OnDownloadProgress?.Invoke(fileName, transferred, total, null));

                        if (success && File.Exists(cacheFilePath))
                        {
                            AppLogger.Info("TelegramService", $"[Disk Cache Mode] Файл '{fileName}' (ID {messageId}) успешно сохранен в кэш.");
                            long diskSize = new FileInfo(cacheFilePath).Length;
                            audit.AddNetworkBytes(diskSize);
                            logicalState.AddNetworkBytes(diskSize);
                            logicalState.MarkDownloadActive();
                            audit.MarkRangeReceived(0, actualTotalSize);
                            if (!isMetadataProbe && audit.IsAllChunksReceived() && audit.LogCompletionOnce())
                            {
                                OnDownloadCompleted?.Invoke(fileName);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("TelegramService", $"[Disk Cache Mode] Ошибка при фоновом скачивании файла ID {messageId}: {ex.Message}.");
                }
                finally
                {
                    fileLock.Release();
                }

                if (File.Exists(cacheFilePath))
                {
                    await ReadFromFileCacheAsync(cacheFilePath, destination, offset, length, messageId);
                    return;
                }
            }

            // 1. Проверяем, есть ли запрашиваемый чанк уже в ОЗУ (был ранее упреждающе выкачан воркером)
            if (!enableDiskCache && TryGetFromMemoryCache(effectiveChannelId, messageId, offset, out var ramCachedRaw, out var ramCachedOffset) && ramCachedRaw != null)
            {
                int availableInChunk = ramCachedRaw.Length - ramCachedOffset;
                int bytesToSend = (int)Math.Min(availableInChunk, length);
                if (bytesToSend == length) // Возвращаем результат сразу, только если кэш закрыл ВСЮ запрошенную клиентом длину
                {
                    try
                    {
                        await destination.WriteAsync(ramCachedRaw, ramCachedOffset, bytesToSend);
                        await destination.FlushAsync();
                        audit.AddRamBytes(bytesToSend);
                        bool shouldLogRam;
                        int suppressedMicro;
                        var logNow = DateTime.UtcNow;
                        lock (readSeq)
                        {
                            RecordReadProgress(readSeq, offset, bytesToSend);
                            readSeq.LastReadTime = logNow;
                            reachedActivationThreshold = readSeq.MaxContiguousReadBytes > activationThresholdBytes;
                            shouldLogRam = TryAcquireRamInfoLog(readSeq, offset / 1048576, offset, bytesToSend, logNow, out suppressedMicro);
                        }
                        bool allReceived = audit.MarkRangeReceived(offset, bytesToSend);
                        if (shouldLogRam)
                        {
                            string suppressedTag = suppressedMicro > 0 ? $" (+{suppressedMicro} микро-чтений)" : string.Empty;
                            AppLogger.Info("TelegramService", $"[Cache RAM] Точечное чтение из ОЗУ для '{fileName}' (ID {messageId}): Глобальный Чанк #{(offset / 1048576) + 1} (смещение {offset:N0}, {bytesToSend:N0} байт){suppressedTag}. {audit.ProgressSummary}.");
                        }
                        else if (AppLogger.EnableDebug)
                        {
                            AppLogger.Debug("TelegramService", $"[Cache RAM] Микро-чтение из ОЗУ для '{fileName}' (ID {messageId}): Глобальный Чанк #{(offset / 1048576) + 1} (смещение {offset:N0}, {bytesToSend:N0} байт).");
                        }

                        if (!isMetadataProbe && allReceived && audit.LogCompletionOnce())
                        {
                            OnDownloadCompleted?.Invoke(fileName);
                        }

                        // Запускаем непрерывный фоновый конвейер скачивания оставшихся чанков файла только при реальном воспроизведении/скачивании
                        if (!isMetadataProbe)
                        {
                            if (reachedActivationThreshold)
                            {
                                audit.MarkStreamingStarted();
                            }
                            TriggerContinuousPrefetch(effectiveChannelId, messageId, document, fileName, actualTotalSize, offset, audit, fullVirtualPath);
                        }
                        return;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Debug("TelegramService", $"Клиент прервал соединение при чтении из RAM кэша: {ex.Message}");
                        return;
                    }
                }
            }

            long currentPos = offset;
            long remainingBytes = length;
            long totalSent = 0;

            while (remainingBytes > 0)
            {
                await EnsureDownloadFloodWaitDelayAsync();

                // 1. Проверяем, есть ли уже нужные байты в быстром кэше оперативной памяти
                if (TryGetFromMemoryCache(effectiveChannelId, messageId, currentPos, out var cachedRaw, out var cachedOffset) && cachedRaw != null)
                {
                    int available = cachedRaw.Length - cachedOffset;
                    int toSend = (int)Math.Min(available, remainingBytes);

                    try
                    {
                        await destination.WriteAsync(cachedRaw, cachedOffset, toSend);
                        await destination.FlushAsync();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Debug("TelegramService", $"Клиент прервал соединение для '{fileName}' (ID {messageId}): {ex.Message}");
                        return;
                    }

                    currentPos += toSend;
                    remainingBytes -= toSend;
                    totalSent += toSend;
                    audit.AddRamBytes(toSend);

                    bool shouldLogStreamRam;
                    int suppressedStreamMicro;
                    var streamLogNow = DateTime.UtcNow;
                    lock (readSeq)
                    {
                        RecordReadProgress(readSeq, currentPos - toSend, toSend);
                        readSeq.LastReadTime = streamLogNow;
                        reachedActivationThreshold = readSeq.MaxContiguousReadBytes > activationThresholdBytes;
                        shouldLogStreamRam = TryAcquireRamInfoLog(readSeq, (currentPos - toSend) / 1048576, currentPos - toSend, toSend, streamLogNow, out suppressedStreamMicro);
                    }

                    bool allReceived = audit.MarkRangeReceived(currentPos - toSend, toSend);

                    if (shouldLogStreamRam)
                    {
                        string suppressedTag = suppressedStreamMicro > 0 ? $" (+{suppressedStreamMicro} микро-чтений)" : string.Empty;
                        AppLogger.Info("TelegramService", $"[Cache RAM] Потоковое чтение из ОЗУ для '{fileName}' (ID {messageId}): смещение {currentPos - toSend:N0}, отдано {toSend:N0} байт ({currentPos:N0} / {actualTotalSize:N0} байт, {(double)currentPos * 100 / Math.Max(1, actualTotalSize):F1}%){suppressedTag}. {audit.ProgressSummary}.");
                    }
                    else if (AppLogger.EnableDebug)
                    {
                        AppLogger.Debug("TelegramService", $"[Cache RAM] Потоковое микро-чтение из ОЗУ для '{fileName}' (ID {messageId}): смещение {currentPos - toSend:N0}, отдано {toSend:N0} байт.");
                    }

                    if (allReceived && audit.LogCompletionOnce())
                    {
                        OnDownloadCompleted?.Invoke(fileName);
                    }

                    // Если мы в режиме стриминга, проверяем необходимость запуска префетча
                    if (!enableDiskCache && !isSmallFile && (!isMetadataProbe || reachedActivationThreshold) && remainingBytes > 0)
                    {
                        if (reachedActivationThreshold)
                        {
                            audit.MarkStreamingStarted();
                        }
                        TriggerContinuousPrefetch(effectiveChannelId, messageId, document, fileName, actualTotalSize, currentPos, audit, fullVirtualPath);
                    }

                    continue;
                }

                // 2. Единый канонический размер чанка MTProto (1 МБ) с монолитным остатком в конце файла:
                // - Каждый полный чанк (#1, #2, #3...) скачивается ровно по 1 048 576 байт (1 МБ).
                // - Последний чанк файла (#N) скачивается ровно на остаток от границы чанка до EOF (1 монолитный запрос).
                // - Маленькие файлы (<= 1 МБ) скачиваются целиком за 1 запрос.
                // Это полностью исключает двойные сетевые раундтрипы (256 КБ + 768 КБ, 256 КБ + 27 КБ) на старте и финише,
                // сокращает задержку первого воспроизведения на 350-500 мс и предотвращает перерасход RPC-квоты Telegram API.
                long chunkOffset = (currentPos / 1048576) * 1048576;
                int internalOffset = (int)(currentPos - chunkOffset);
                int requestLimit = (int)Math.Min(1048576L, actualTotalSize - chunkOffset);
                long clientSliceLen = Math.Min(remainingBytes, actualTotalSize - currentPos);
                long iterContiguous;
                lock (readSeq)
                {
                    iterContiguous = PreviewContiguousReadBytes(readSeq, currentPos, clientSliceLen);
                }
                bool isCurrentChunkProbe = EvaluateIsMetadataProbe(iterContiguous, audit, logicalState, activationThresholdBytes);
                if (!isCurrentChunkProbe)
                {
                    isMetadataProbe = false;
                    logicalState.MarkDownloadActive();
                }

                string procTag = !string.IsNullOrEmpty(callerProcess) ? callerProcess : "неизвестен";
                AppLogger.Info("TelegramService", $"[ReadReq] '{fileName}' (ID {messageId}) | процесс: {procTag} | клиент: смещение {currentPos:N0}, длина {clientSliceLen:N0} б | чанк #{(chunkOffset / 1048576) + 1}/{totalChunks} | непрерывно: {iterContiguous:N0}/{activationThresholdBytes:N0} б | зонд: {(isCurrentChunkProbe ? "ДА" : "НЕТ")}");

                if (_workerPool == null) InitWorkerPool();
                if (_workerPool != null)
                {
                    var chunkTask = _workerPool.EnqueueChunk(
                        effectiveChannelId,
                        messageId,
                        document,
                        fileName,
                        actualTotalSize,
                        chunkOffset,
                        requestLimit: requestLimit,
                        isHighPriority: true,
                        onChunkReceived: (chunkBytes, offset) =>
                        {
                            audit.AddNetworkBytes(chunkBytes.Length);
                            logicalState.AddNetworkBytes(chunkBytes.Length);
                            bool allReceived = audit.MarkRangeReceived(offset, chunkBytes.Length);
                            StoreChunkInMemoryCache(effectiveChannelId, messageId, offset, chunkBytes, cacheTtlMinutes);
                            OnChunkCached?.Invoke(fileName, offset + chunkBytes.Length, actualTotalSize);
                            if (allReceived && audit.LogCompletionOnce())
                            {
                                OnDownloadCompleted?.Invoke(fileName);
                            }
                        },
                        onProgress: (transferred, total) =>
                        {
                            long networkBytes = audit.AddActualNetworkBytes(transferred);
                            if (!isCurrentChunkProbe)
                            {
                                OnDownloadProgress?.Invoke(fileName, chunkOffset + transferred, actualTotalSize, networkBytes);
                            }
                        },
                        fullVirtualPath: fullVirtualPath);

                    var raw = await chunkTask;
                    if (raw != null && raw.Length > 0)
                    {
                        if (internalOffset >= raw.Length)
                        {
                            string msg = $"Файл '{fileName}' (ID {messageId}) короче ожидаемого: смещение в чанке {internalOffset:N0} б >= получено {raw.Length:N0} б (в БД {actualTotalSize:N0} б, в Telegram {document.size:N0} б).";
                            AppLogger.Warn("TelegramService", $"[MTProto] {msg}");
                            NotifyFileReadError(effectiveChannelId, messageId, fileName, msg);
                            throw new InvalidDataException(msg);
                        }

                        int available = raw.Length - internalOffset;
                        int toSend = (int)Math.Min(available, remainingBytes);

                        try
                        {
                            await destination.WriteAsync(raw, internalOffset, toSend);
                            await destination.FlushAsync();
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Debug("TelegramService", $"Клиент прервал соединение для '{fileName}' (ID {messageId}): {ex.Message}");
                            return;
                        }

                        currentPos += toSend;
                        remainingBytes -= toSend;
                        totalSent += toSend;

                        lock (readSeq)
                        {
                            RecordReadProgress(readSeq, currentPos - toSend, toSend);
                            readSeq.LastReadTime = DateTime.UtcNow;
                            reachedActivationThreshold = readSeq.MaxContiguousReadBytes > activationThresholdBytes;
                        }

                        bool isDownloadProgress = !isCurrentChunkProbe || logicalState.IsDownloadActive || logicalState.NetworkBytes > MetadataProbeNetworkBytesLimit;
                        if (isDownloadProgress)
                        {
                            isMetadataProbe = false;
                            logicalState.MarkDownloadActive();
                            if (reachedActivationThreshold)
                            {
                                audit.MarkStreamingStarted();
                            }
                            OnDownloadProgress?.Invoke(fileName, currentPos, actualTotalSize, audit.ActualNetworkBytes);
                        }
                        else
                        {
                            if (!logicalState.IsMetadataCompleted)
                            {
                                OnMetadataProgress?.Invoke(metadataDisplayName, logicalState.NetworkBytes, effectiveLogicalTotalSize);
                            }
                            OnChunkCached?.Invoke(fileName, audit.NetworkBytes, actualTotalSize);
                        }

                        // Если Telegram вернул меньше данных, чем requestLimit — достигнут конец файла
                        if (raw.Length < requestLimit && remainingBytes > 0)
                        {
                            break;
                        }

                        if (!enableDiskCache && !isSmallFile && !isCurrentChunkProbe && remainingBytes > 0)
                        {
                            TriggerContinuousPrefetch(effectiveChannelId, messageId, document, fileName, actualTotalSize, currentPos, audit, fullVirtualPath);
                        }

                        continue;
                    }
                    else
                    {
                        string msg = $"Не удалось получить чанк смещением {chunkOffset} для '{fileName}' (ID {messageId}) из пула воркеров.";
                        AppLogger.Warn("TelegramService", msg);
                        NotifyFileReadError(effectiveChannelId, messageId, fileName, $"Ошибка чтения '{fileName}' (ID {messageId}). Проверьте лог или целостность файла в Telegram.");
                        throw new IOException(msg);
                    }
                }
            }

            if (audit.IsAllChunksReceived())
            {
                if (audit.LogCompletionOnce())
                {
                    OnDownloadCompleted?.Invoke(fileName);
                }
            }
            else if (isMetadataProbe && !reachedActivationThreshold && !logicalState.IsDownloadActive && logicalState.NetworkBytes <= MetadataProbeNetworkBytesLimit)
            {
                if (logicalState.TryMarkMetadataCompletedOnce())
                {
                    audit.LogMetadataCompletedOnce();
                    OnMetadataCompleted?.Invoke(metadataDisplayName);
                }
            }
            else if (!enableDiskCache && !isSmallFile)
            {
                if (reachedActivationThreshold)
                {
                    audit.MarkStreamingStarted();
                    logicalState.MarkDownloadActive();
                }
                // Запускаем непрерывный фоновый конвейер воркеров MTProto строго ПОСЛЕ того, как текущий чанк скачан и готов в RAM
                TriggerContinuousPrefetch(effectiveChannelId, messageId, document, fileName, actualTotalSize, currentPos, audit, fullVirtualPath);
            }
        }

        private static bool EvaluateIsMetadataProbe(
            long contiguousReadBytes,
            NetworkTransferAudit audit,
            LogicalFileTransferState logicalState,
            long activationThresholdBytes)
        {
            // Как только по логическому файлу началось активное чтение (порог непрерывного чтения,
            // флаг активного скачивания или скачано более 4 МБ из сети по всем частям файла) —
            // все дальнейшие запросы (включая хвост файла) перестают быть зондами метаданных.
            bool hasActiveDownload =
                audit.HasStreamingStarted ||
                logicalState.IsDownloadActive ||
                contiguousReadBytes > activationThresholdBytes ||
                logicalState.NetworkBytes > MetadataProbeNetworkBytesLimit;

            return !hasActiveDownload;
        }

        /// <summary>
        /// Постановка упреждающих чанков в единый глобальный пул воркеров MTProto.
        /// Не создает новых пулов и исключает дублирование сетевых запросов.
        /// </summary>
        private void TriggerContinuousPrefetch(long channelId, int messageId, TL.Document document, string fileName, long actualTotalSize, long currentReadOffset, NetworkTransferAudit audit, string? fullVirtualPath = null)
        {
            bool enableDiskCache = _currentSettings.Server.EnableDiskReadCache;
            if (enableDiskCache || document == null || actualTotalSize <= 1048576 || _client == null) return;

            // Проверяем порог активации упреждения по реально прочитанному непрерывному объёму (без дыр и повторов)
            long activationThresholdBytes = Math.Max(1, _currentSettings.Server.StreamingActivationThresholdMb) * 1048576L;
            if (_fileReadSequences.TryGetValue((channelId, messageId), out var seq))
            {
                lock (seq)
                {
                    if (seq.MaxContiguousReadBytes <= activationThresholdBytes)
                    {
                        return;
                    }
                }
            }

            int windowMb = ResolvePrefetchWindowMb(fileName);
            if (windowMb <= 0) return;

            audit.MarkStreamingStarted();

            if (_workerPool == null)
            {
                InitWorkerPool();
                if (_workerPool == null) return;
            }

            int cacheTtlMinutes = _currentSettings.Server.ChunkMemoryCacheTtlMinutes;
            long windowBytes = (long)windowMb * 1024 * 1024;
            long startChunkOffset = (currentReadOffset / 1048576) * 1048576;

            var newChunksToQueue = new List<long>();
            long totalBytesToQueue = 0;

            // 1. Проверяем текущий чанк: если он скачан лишь частично (например, 256 КБ зонд), сначала докачиваем его!
            int startExpectedSize = (int)Math.Min(1048576L, actualTotalSize - startChunkOffset);
            bool currentInRam = TryGetFromMemoryCache(channelId, messageId, startChunkOffset, out var currData, out _) && (currData != null && currData.Length >= startExpectedSize);
            bool currentInFlight = _workerPool.IsChunkInFlight(channelId, messageId, startChunkOffset);

            if (!currentInRam && !currentInFlight)
            {
                newChunksToQueue.Add(startChunkOffset);
                totalBytesToQueue += startExpectedSize;
            }

            // 2. Сканируем строго следующие чанки в пределах окна упреждения
            long scanOffset = startChunkOffset + 1048576;
            long maxPrefetchLimit = Math.Min(actualTotalSize, scanOffset + windowBytes);

            while (scanOffset < maxPrefetchLimit)
            {
                int expectedSize = (int)Math.Min(1048576L, actualTotalSize - scanOffset);
                bool inRam = TryGetFromMemoryCache(channelId, messageId, scanOffset, out var cachedData, out _) && (cachedData != null && cachedData.Length >= expectedSize);
                bool inFlight = _workerPool.IsChunkInFlight(channelId, messageId, scanOffset);

                if (!inRam && !inFlight)
                {
                    newChunksToQueue.Add(scanOffset);
                    totalBytesToQueue += expectedSize;
                }
                scanOffset += 1048576;
            }

            if (newChunksToQueue.Count > 0)
            {
                int totalChunks = (int)Math.Ceiling((double)actualTotalSize / 1048576.0);
                int firstChunk = (int)(newChunksToQueue[0] / 1048576) + 1;
                int lastChunk = (int)(newChunksToQueue[^1] / 1048576) + 1;
                double mb = (double)totalBytesToQueue / (1024.0 * 1024.0);
                int activeWorkers = _workerPool.ActiveWorkerCount;

                string rangeStr = firstChunk == lastChunk
                    ? $"чанк #{firstChunk}"
                    : $"чанки #{firstChunk}..#{lastChunk}";

                string workerWord = activeWorkers switch
                {
                    >= 1 and <= 4 => "воркера",
                    _ => "воркеров"
                };

                string pathTag = !string.IsNullOrEmpty(fullVirtualPath) ? $" ({fullVirtualPath})" : "";
                AppLogger.Info("MtprotoWorkerPool", $"[RAM Streaming] Скачивание {mb:0.00} МБ ({rangeStr} из {totalChunks}) для '{fileName}'{pathTag} через {activeWorkers} {workerWord} MTProto...");

                foreach (var chunkOffsetToQueue in newChunksToQueue)
                {
                    _workerPool.EnqueueChunk(
                        channelId,
                        messageId,
                        document,
                        fileName,
                        actualTotalSize,
                        chunkOffsetToQueue,
                        requestLimit: 1048576,
                        isHighPriority: false,
                        onChunkReceived: (chunkBytes, chunkOffset) =>
                        {
                            audit.AddNetworkBytes(chunkBytes.Length);
                            bool allReceived = audit.MarkRangeReceived(chunkOffset, chunkBytes.Length);
                            StoreChunkInMemoryCache(channelId, messageId, chunkOffset, chunkBytes, cacheTtlMinutes);

                            OnChunkCached?.Invoke(fileName, chunkOffset + chunkBytes.Length, actualTotalSize);

                            if (allReceived && audit.LogCompletionOnce())
                            {
                                OnDownloadCompleted?.Invoke(fileName);
                            }
                        },
                        onProgress: (transferred, total) =>
                        {
                            long networkBytes = audit.AddActualNetworkBytes(transferred);
                            OnDownloadProgress?.Invoke(fileName, chunkOffsetToQueue + transferred, actualTotalSize, networkBytes);
                        },
                        fullVirtualPath: fullVirtualPath);
                }
            }
        }

        public async Task<bool> DeleteFileFromTelegramAsync(int messageId, long? channelId = null)
        {
            return await DeleteFilesFromTelegramAsync(new System.Collections.Generic.List<int> { messageId }, channelId);
        }

        public async Task<bool> DeleteFilesFromTelegramAsync(System.Collections.Generic.List<int> messageIds, long? channelId = null)
        {
            if (messageIds == null || messageIds.Count == 0) return true;

            // Фильтруем только валидные положительные ID, исключая дубликаты
            var validIds = messageIds.Where(id => id > 0).Distinct().ToList();
            if (validIds.Count == 0) return true;

            await EnsureBackgroundFloodWaitDelayAsync();

            if (_client == null || !IsAuthorized)
                throw new InvalidOperationException("Клиент Telegram не подключен или не авторизован.");

            try
            {
                const int batchSize = 100;

                if (channelId.HasValue && channelId.Value != 0)
                {
                    var peer = await GetStoragePeerAsync(channelId.Value);
                    bool isChannel = peer is TL.InputPeerChannel;

                    for (int i = 0; i < validIds.Count; i += batchSize)
                    {
                        var count = Math.Min(batchSize, validIds.Count - i);
                        var batch = validIds.GetRange(i, count).ToArray();

                        await DeleteBatchWithBisectAsync(peer, isChannel, batch);
                    }
                }
                else
                {
                    // Группируем сообщения по их каналам для корректного удаления из разных каналов
                    var channelGroups = new Dictionary<long, List<int>>();
                    foreach (var id in validIds)
                    {
                        long chKey = _repository?.GetChannelIdByTgMessageId(id) ?? 0L;
                        if (!channelGroups.TryGetValue(chKey, out var list))
                        {
                            list = new List<int>();
                            channelGroups[chKey] = list;
                        }
                        list.Add(id);
                    }

                    foreach (var kvp in channelGroups)
                    {
                        try
                        {
                            var peer = await GetStoragePeerAsync(kvp.Key != 0L ? kvp.Key : (long?)null);
                            bool isChannel = peer is TL.InputPeerChannel;

                            for (int i = 0; i < kvp.Value.Count; i += batchSize)
                            {
                                var count = Math.Min(batchSize, kvp.Value.Count - i);
                                var batch = kvp.Value.GetRange(i, count).ToArray();

                                await DeleteBatchWithBisectAsync(peer, isChannel, batch);
                            }
                        }
                        catch (Exception ex) when (kvp.Key != 0L && (ex.Message.Contains("не найден") || ex.Message.Contains("CHANNEL_INVALID") || ex.Message.Contains("CHANNEL_PRIVATE")))
                        {
                            AppLogger.Info("TelegramService", $"[DeletionQueue] Канал Telegram ID {kvp.Key} уже удален или недоступен. {kvp.Value.Count} сообщений считаются очищенными.");
                        }
                    }
                }
                return true;
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                AppLogger.Warn("TelegramService", $"Удаление сообщений приостановлено из-за FLOOD_WAIT ({rpcEx.X} сек).");
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Error("TelegramService", $"Критическая ошибка при удалении сообщений из Telegram: {ex.Message}", ex);
                return false;
            }
        }

        /// <summary>
        /// Отказоустойчивое удаление пакета сообщений с применением алгоритма бинарного деления (Биссекции).
        /// При возникновении ошибки (например, MESSAGE_ID_INVALID из-за уже удаленного сообщения)
        /// пакет делится пополам, позволяя успешно удалить все валидные сообщения за минимальное число запросов.
        /// </summary>
        private async Task DeleteBatchWithBisectAsync(TL.InputPeer peer, bool isChannel, int[] ids)
        {
            if (ids == null || ids.Length == 0 || _client == null) return;
            await EnsureBackgroundFloodWaitDelayAsync();
            await EnsureBackgroundPacingDelayAsync();

            AppLogger.Debug("TelegramService", $"[DeleteBatchWithBisectAsync] Отправка запроса на удаление {ids.Length} сообщений: [{string.Join(", ", ids)}]");

            try
            {
                BeginBackgroundRpc();
                try
                {
                    if (isChannel && peer is TL.InputPeerChannel pc)
                    {
                        var channel = new TL.InputChannel(pc.channel_id, pc.access_hash);
                        var deleteReq = new TL.Methods.Channels_DeleteMessages
                        {
                            channel = channel,
                            id = ids
                        };
                        await _client.Invoke(deleteReq);
                    }
                    else
                    {
                        var deleteReq = new TL.Methods.Messages_DeleteMessages
                        {
                            id = ids
                        };
                        await _client.Invoke(deleteReq);
                    }
                }
                finally
                {
                    EndBackgroundRpc();
                }

                RecordDeleteHourlyRequest(ids.Length);
                AppLogger.Info("TelegramService", $"Пакет из {ids.Length} сообщений успешно удален из Telegram.");
                AppLogger.Debug("TelegramService", $"Удалены Telegram ID: [{string.Join(", ", ids)}]");
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420) // FLOOD_WAIT_X — не бисектируем и не теряем сообщения!
            {
                TriggerBackgroundFloodWait(rpcEx.X, $"удаление {ids.Length} сообщений");
                throw;
            }
            catch (Exception ex)
            {
                // Если остался всего 1 элемент и он упал (например, MESSAGE_ID_INVALID или уже удален в TG вручную)
                if (ids.Length == 1)
                {
                    AppLogger.Warn("TelegramService", $"Пропущено невалидное или уже удаленное сообщение ID {ids[0]}: {ex.Message}");
                    return;
                }

                // Иначе делим группу пополам (биссекция)
                int mid = ids.Length / 2;
                var left = ids.Take(mid).ToArray();
                var right = ids.Skip(mid).ToArray();

                AppLogger.Warn("TelegramService", $"Сбой при пакетном удалении группы из {ids.Length} сообщений ({ex.Message}). Разделяем пополам на {left.Length} и {right.Length}...");
                await DeleteBatchWithBisectAsync(peer, isChannel, left);
                await DeleteBatchWithBisectAsync(peer, isChannel, right);
            }
        }

        private static readonly object _channelIconLock = new();
        private static byte[]? _cachedChannelIconJpeg;

        /// <summary>
        /// Возвращает кэшированный JPEG-снимок встроенной иконки приложения (256x256) для аватарки каналов Telegram.
        /// </summary>
        private static byte[]? GetChannelIconJpegBytes()
        {
            lock (_channelIconLock)
            {
                if (_cachedChannelIconJpeg != null)
                    return _cachedChannelIconJpeg;

                try
                {
                    using var iconImage = TGramFS.UI.AppIconHelper.GetAppIconBitmap(256, 256);
                    if (iconImage == null)
                        return null;

                    using var canvas = new System.Drawing.Bitmap(256, 256, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    using (var g = System.Drawing.Graphics.FromImage(canvas))
                    {
                        g.Clear(System.Drawing.Color.White);
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                        g.DrawImage(iconImage, 0, 0, 256, 256);
                    }

                    using var outMs = new MemoryStream();
                    var encoder = GetEncoder(System.Drawing.Imaging.ImageFormat.Jpeg);
                    if (encoder != null)
                    {
                        using var encoderParams = new System.Drawing.Imaging.EncoderParameters(1);
                        encoderParams.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
                        canvas.Save(outMs, encoder, encoderParams);
                    }
                    else
                    {
                        canvas.Save(outMs, System.Drawing.Imaging.ImageFormat.Jpeg);
                    }

                    _cachedChannelIconJpeg = outMs.ToArray();
                    return _cachedChannelIconJpeg;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("TelegramService", $"Не удалось подготовить JPEG-иконку канала из ресурсов: {ex.Message}");
                    return null;
                }
            }
        }

        /// <summary>
        /// Устанавливает стандартную иконку приложения в качестве аватарки нового канала Telegram.
        /// Ошибки загрузки фото не прерывают процесс создания канала.
        /// </summary>
        private async Task TrySetDefaultChannelPhotoAsync(TL.Channel channel)
        {
            if (_client == null || !IsAuthorized || channel == null || channel.ID == 0)
                return;

            try
            {
                byte[]? jpegBytes = GetChannelIconJpegBytes();
                if (jpegBytes == null || jpegBytes.Length == 0)
                {
                    AppLogger.Warn("TelegramService", $"Не удалось подготовить иконку канала для '{channel.Title}' (ID: {channel.ID}).");
                    return;
                }

                await EnsureBackgroundFloodWaitDelayAsync();

                BeginBackgroundRpc();
                try
                {
                    using var ms = new MemoryStream(jpegBytes, writable: false);
                    var inputFile = await _client.UploadFileAsync(ms, "tgramfs_channel_icon.jpg");
                    var photo = new TL.InputChatUploadedPhoto
                    {
                        flags = TL.InputChatUploadedPhoto.Flags.has_file,
                        file = inputFile
                    };

                    await _client.Channels_EditPhoto(new TL.InputChannel(channel.ID, channel.access_hash), photo);
                }
                finally
                {
                    EndBackgroundRpc();
                }
                AppLogger.Info("TelegramService", $"Установлена стандартная иконка для канала '{channel.Title}' (ID: {channel.ID}).");
            }
            catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
            {
                TriggerBackgroundFloodWait(rpcEx.X, $"иконка канала '{channel.Title}'");
                AppLogger.Warn("TelegramService", $"Не удалось установить иконку для канала '{channel.Title}' (ID: {channel.ID}) из-за FLOOD_WAIT ({rpcEx.X} сек).");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TelegramService", $"Не удалось установить иконку для канала '{channel.Title}' (ID: {channel.ID}): {ex.Message}");
            }
        }

        #region Telegram Dialog Folder Grouping

        private async Task TrySyncChannelToTelegramFolderInBackgroundAsync()
        {
            try
            {
                await SyncChannelsToTelegramFolderAsync(overrideTitle: null, createIfMissing: false, isBackgroundStartupOrCreate: true);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TelegramService", $"[TelegramFolder] Ошибка добавления нового канала в папку Telegram: {ex.Message}");
            }
        }

        private void EmitFolderWarningOnce(string warningKey, string message, bool isError = false)
        {
            if (string.Equals(_lastFolderWarningKey, warningKey, StringComparison.Ordinal))
            {
                return;
            }
            _lastFolderWarningKey = warningKey;
            try
            {
                OnTelegramFolderWarning?.Invoke(message, isError);
            }
            catch { }
        }

        /// <summary>
        /// Синхронизирует все активные каналы из таблицы telegram_channels (включая канал бэкапов) с указанной папкой в Telegram.
        /// Поиск папки выполняется строго по точному совпадению названия с учётом регистра (StringComparison.Ordinal).
        /// </summary>
        public async Task<TelegramFolderSyncResult> SyncChannelsToTelegramFolderAsync(
            string? overrideTitle = null,
            bool createIfMissing = false,
            bool isBackgroundStartupOrCreate = false)
        {
            if (_client == null || !IsAuthorized)
            {
                return new TelegramFolderSyncResult
                {
                    Status = TelegramFolderSyncStatus.NotAuthorized,
                    Message = "Клиент Telegram не подключен или не авторизован."
                };
            }

            var account = _repository?.GetActiveTelegramAccount();
            if (account == null)
            {
                return new TelegramFolderSyncResult
                {
                    Status = TelegramFolderSyncStatus.Disabled,
                    Message = "Активный аккаунт Telegram не найден в базе данных."
                };
            }

            if (isBackgroundStartupOrCreate && !account.TgFolderEnabled)
            {
                return new TelegramFolderSyncResult
                {
                    Status = TelegramFolderSyncStatus.Disabled,
                    FolderTitle = account.TgFolderTitle,
                    Message = "Группировка каналов в папку Telegram отключена."
                };
            }

            string targetTitle = !string.IsNullOrWhiteSpace(overrideTitle)
                ? overrideTitle.Trim()
                : (account.TgFolderTitle?.Trim() ?? "TGramFS");
            if (string.IsNullOrEmpty(targetTitle))
            {
                targetTitle = "TGramFS";
            }
            if (targetTitle.Length > 12)
            {
                targetTitle = targetTitle.Substring(0, 12);
            }

            await _telegramFolderSyncLock.WaitAsync();
            try
            {
                if (_client == null || !IsAuthorized)
                {
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.NotAuthorized,
                        FolderTitle = targetTitle,
                        Message = "Клиент Telegram не подключен или не авторизован."
                    };
                }

                if (isBackgroundStartupOrCreate)
                {
                    DateTime bgFloodUntil = _backgroundFloodWaitUntilUtc > _sessionFloodWaitUntilUtc
                        ? _backgroundFloodWaitUntilUtc
                        : _sessionFloodWaitUntilUtc;
                    if (bgFloodUntil > DateTime.UtcNow)
                    {
                        int bgFloodSec = Math.Max(1, (int)Math.Ceiling((bgFloodUntil - DateTime.UtcNow).TotalSeconds));
                        AppLogger.Debug("TelegramService", $"[TelegramFolder] Синхронизация папки '{targetTitle}' пропущена из-за активного FLOOD_WAIT ({bgFloodSec} сек).");
                        return new TelegramFolderSyncResult
                        {
                            Status = TelegramFolderSyncStatus.FloodWait,
                            FolderTitle = targetTitle,
                            Message = $"Активен FLOOD_WAIT ({bgFloodSec} сек)."
                        };
                    }
                }
                else
                {
                    await EnsureBackgroundFloodWaitDelayAsync();
                }

                TL.Messages_DialogFilters? dialogFiltersResp;
                BeginBackgroundRpc();
                try
                {
                    dialogFiltersResp = await _client.Messages_GetDialogFilters();
                }
                catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
                {
                    TriggerBackgroundFloodWait(rpcEx.X, $"чтение папок Telegram '{targetTitle}'");
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.FloodWait,
                        FolderTitle = targetTitle,
                        Message = $"Telegram временно ограничил запросы (FLOOD_WAIT {rpcEx.X} сек)."
                    };
                }
                finally
                {
                    EndBackgroundRpc();
                }

                var filters = dialogFiltersResp?.filters ?? Array.Empty<TL.DialogFilterBase>();
                int userFoldersCount = filters.Count(f => f != null && f.ID > 0);
                bool isPremium = CurrentUser?.IsPremium ?? false;
                int folderLimit = isPremium ? 20 : 10;
                bool isSlotsLikelyFull = !isPremium && userFoldersCount >= folderLimit;

                var matchedFilters = new List<TL.DialogFilter>();
                TL.DialogFilterChatlist? matchedChatlist = null;

                foreach (var f in filters)
                {
                    if (f == null || f.ID <= 0) continue;
                    string fTitle = f.Title?.text ?? string.Empty;
                    if (string.Equals(fTitle, targetTitle, StringComparison.Ordinal))
                    {
                        if (f is TL.DialogFilter df)
                        {
                            matchedFilters.Add(df);
                        }
                        else if (f is TL.DialogFilterChatlist cl && matchedChatlist == null)
                        {
                            matchedChatlist = cl;
                        }
                    }
                }

                if (matchedFilters.Count == 0 && matchedChatlist != null)
                {
                    string msg = $"Папка «{targetTitle}» является общей папкой по ссылке (Chatlist). Telegram не позволяет добавлять туда приватные каналы. Укажите другое имя папки.";
                    AppLogger.Warn("TelegramService", $"[TelegramFolder] {msg}");
                    if (isBackgroundStartupOrCreate)
                    {
                        _folderStartupSyncCompleted = true;
                        EmitFolderWarningOnce($"chatlist:{targetTitle}", msg, isError: false);
                    }
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.SharedChatlistUnsupported,
                        FolderTitle = targetTitle,
                        UserFoldersCount = userFoldersCount,
                        FolderLimit = folderLimit,
                        IsSlotsFull = isSlotsLikelyFull,
                        Message = msg
                    };
                }

                var dbChannels = _repository?.GetTelegramChannels(account.Id) ?? new List<TelegramChannel>();
                var candidateChannels = dbChannels.Where(c => c.ChannelId > 0).ToList();

                // Если в UI при настройке найдено 2+ папок с целевым именем — всегда запрещаем привязку, чтобы не ошибиться с папкой
                if (matchedFilters.Count > 1 && !isBackgroundStartupOrCreate)
                {
                    string dupUiMsg =
                        $"В Telegram найдено несколько папок ({matchedFilters.Count}) с названием «{targetTitle}».\n\n" +
                        $"Чтобы каналы не попали в чужую папку и не перемешались, укажите другое уникальное название или временно переименуйте дублирующую папку в Telegram на время настройки.\n" +
                        $"(После добавления каналов папку можно переименовать обратно — в дальнейшем программа будет определять нужную папку по основному каналу и каналу бэкапов базы.)";
                    AppLogger.Warn("TelegramService", $"[TelegramFolder] Настройка прервана: найдено {matchedFilters.Count} папок с названием «{targetTitle}».");
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.AmbiguousDuplicate,
                        FolderTitle = targetTitle,
                        UserFoldersCount = userFoldersCount,
                        FolderLimit = folderLimit,
                        IsSlotsFull = isSlotsLikelyFull,
                        Message = dupUiMsg
                    };
                }

                TL.DialogFilter? matchedFilter = null;
                if (matchedFilters.Count == 1)
                {
                    matchedFilter = matchedFilters[0];
                }
                else if (matchedFilters.Count > 1)
                {
                    var anchorChannelIds = new HashSet<long>(
                        candidateChannels
                            .Where(c => c.IsPrimary || string.Equals(c.ChannelType, "backup", StringComparison.OrdinalIgnoreCase))
                            .Select(c => c.ChannelId));
                    var allCandidateChannelIds = new HashSet<long>(candidateChannels.Select(c => c.ChannelId));

                    var foldersWithAnchors = new List<TL.DialogFilter>();
                    var foldersWithAnyTgChannel = new List<TL.DialogFilter>();

                    foreach (var df in matchedFilters)
                    {
                        var peerIds = new HashSet<long>(
                            (df.include_peers ?? Array.Empty<TL.InputPeer>())
                            .Concat(df.pinned_peers ?? Array.Empty<TL.InputPeer>())
                            .OfType<TL.InputPeerChannel>()
                            .Select(p => p.channel_id));

                        if (anchorChannelIds.Count > 0 && anchorChannelIds.Any(id => peerIds.Contains(id)))
                        {
                            foldersWithAnchors.Add(df);
                        }
                        if (allCandidateChannelIds.Count > 0 && allCandidateChannelIds.Any(id => peerIds.Contains(id)))
                        {
                            foldersWithAnyTgChannel.Add(df);
                        }
                    }

                    if (foldersWithAnchors.Count == 1 && foldersWithAnyTgChannel.Count == 1)
                    {
                        matchedFilter = foldersWithAnchors[0];
                        AppLogger.Debug("TelegramService", $"[TelegramFolder] Найдено {matchedFilters.Count} папок «{targetTitle}»; целевая папка однозначно определена по якорным каналам (FilterId={matchedFilter.ID}).");
                    }
                    else
                    {
                        _folderStartupSyncCompleted = true;
                        bool splitAcrossFolders = foldersWithAnyTgChannel.Count > 1;
                        string warnMsg = splitAcrossFolders
                            ? $"В Telegram найдено несколько папок ({matchedFilters.Count}) с названием «{targetTitle}», а каналы TGramFS находятся сразу в нескольких из них. Почистите дубли в Telegram, переименуйте лишнюю папку и оставьте основной канал и канал бэкапов базы только в нужной папке."
                            : $"В Telegram найдено несколько папок ({matchedFilters.Count}) с названием «{targetTitle}», и ни в одной не найдены основной канал или канал бэкапов базы. Переименуйте одну из папок в Telegram или поместите в нужную папку основной и бэкап-канал как маркеры.";

                        AppLogger.Warn("TelegramService", $"[TelegramFolder] {warnMsg}");
                        EmitFolderWarningOnce($"duplicate:{(splitAcrossFolders ? "split" : "missing")}:{targetTitle}", warnMsg, isError: false);

                        return new TelegramFolderSyncResult
                        {
                            Status = TelegramFolderSyncStatus.AmbiguousDuplicate,
                            FolderTitle = targetTitle,
                            UserFoldersCount = userFoldersCount,
                            FolderLimit = folderLimit,
                            IsSlotsFull = isSlotsLikelyFull,
                            Message = warnMsg
                        };
                    }
                }

                // Если у старой записи в базе вдруг отсутствует AccessHash, пробуем добрать из GetAllChats
                if (candidateChannels.Any(c => c.AccessHash == 0))
                {
                    try
                    {
                        BeginBackgroundRpc();
                        TL.Messages_Chats? allChats;
                        try
                        {
                            allChats = await _client.Messages_GetAllChats();
                        }
                        finally
                        {
                            EndBackgroundRpc();
                        }

                        if (allChats != null)
                        {
                            foreach (var ch in candidateChannels.Where(c => c.AccessHash == 0))
                            {
                                if (allChats.chats.TryGetValue(ch.ChannelId, out var chatObj) && chatObj is TL.Channel tlCh)
                                {
                                    ch.AccessHash = tlCh.access_hash;
                                    if (string.Equals(ch.ChannelType, "backup", StringComparison.OrdinalIgnoreCase))
                                    {
                                        _repository?.SaveOrUpdateBackupChannel(account.Id, tlCh.ID, tlCh.access_hash, tlCh.Title);
                                    }
                                    else
                                    {
                                        _repository?.SaveOrUpdateTelegramChannel(account.Id, tlCh.ID, tlCh.access_hash, tlCh.Title, isPrimary: ch.IsPrimary);
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception exChats)
                    {
                        AppLogger.Debug("TelegramService", $"[TelegramFolder] Не удалось добрать AccessHash каналов: {exChats.Message}");
                    }
                }

                var validChannels = candidateChannels.Where(c => c.ChannelId > 0 && c.AccessHash != 0).ToList();

                // Сценарий 1: Целевая папка найдена в Telegram по точному имени
                if (matchedFilter != null)
                {
                    if (validChannels.Count == 0)
                    {
                        _folderStartupSyncCompleted = true;
                        _lastFolderWarningKey = null;
                        return new TelegramFolderSyncResult
                        {
                            Status = TelegramFolderSyncStatus.Success,
                            FolderTitle = targetTitle,
                            AddedCount = 0,
                            TotalChannelsCount = 0,
                            UserFoldersCount = userFoldersCount,
                            FolderLimit = folderLimit,
                            IsSlotsFull = isSlotsLikelyFull,
                            Message = $"Папка «{targetTitle}» найдена. Каналы будут добавлены по мере создания."
                        };
                    }

                    var existingPeerIds = new HashSet<long>(
                        (matchedFilter.include_peers ?? Array.Empty<TL.InputPeer>())
                        .Concat(matchedFilter.pinned_peers ?? Array.Empty<TL.InputPeer>())
                        .OfType<TL.InputPeerChannel>()
                        .Select(p => p.channel_id));

                    var missingChannels = validChannels.Where(c => !existingPeerIds.Contains(c.ChannelId)).ToList();
                    if (missingChannels.Count == 0)
                    {
                        _folderStartupSyncCompleted = true;
                        _lastFolderWarningKey = null;
                        AppLogger.Debug("TelegramService", $"[TelegramFolder] Папка «{targetTitle}» уже содержит все активные каналы ({validChannels.Count}).");
                        return new TelegramFolderSyncResult
                        {
                            Status = TelegramFolderSyncStatus.Success,
                            FolderTitle = targetTitle,
                            AddedCount = 0,
                            TotalChannelsCount = validChannels.Count,
                            UserFoldersCount = userFoldersCount,
                            FolderLimit = folderLimit,
                            IsSlotsFull = isSlotsLikelyFull,
                            Message = $"Все каналы ({validChannels.Count}) уже находятся в папке «{targetTitle}»."
                        };
                    }

                    var basePeers = (matchedFilter.include_peers ?? Array.Empty<TL.InputPeer>()).ToList();
                    var updatedResult = await UpdateDialogFilterWithFallbackAsync(
                        matchedFilter,
                        basePeers,
                        missingChannels,
                        validChannels.Count,
                        targetTitle,
                        userFoldersCount,
                        folderLimit,
                        isSlotsLikelyFull,
                        isBackgroundStartupOrCreate);

                    if (updatedResult.Status == TelegramFolderSyncStatus.Success)
                    {
                        _folderStartupSyncCompleted = true;
                        _lastFolderWarningKey = null;
                    }
                    return updatedResult;
                }

                // Сценарий 2: Папка с точным именем не найдена
                if (!createIfMissing)
                {
                    if (isBackgroundStartupOrCreate)
                    {
                        _folderStartupSyncCompleted = true;
                        string warnMsg = $"Папка Telegram «{targetTitle}» не найдена (поиск с учётом регистра). Проверьте папку в Telegram или укажите новую в «Управлении папками».";
                        AppLogger.Warn("TelegramService", $"[TelegramFolder] {warnMsg}");
                        EmitFolderWarningOnce($"notfound:{targetTitle}", warnMsg, isError: false);
                    }

                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.NotFound,
                        FolderTitle = targetTitle,
                        TotalChannelsCount = validChannels.Count,
                        UserFoldersCount = userFoldersCount,
                        FolderLimit = folderLimit,
                        IsSlotsFull = isSlotsLikelyFull,
                        Message = $"Папка «{targetTitle}» не найдена в Telegram."
                    };
                }

                // Сценарий 3: Создаём новую папку (только при явном запросе из UI)
                if (isSlotsLikelyFull)
                {
                    string fullMsg = $"Все слоты папок Telegram ({userFoldersCount} из {folderLimit}) уже заняты. Освободите одну папку в Telegram или укажите точное имя уже существующей папки.";
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.FolderSlotsFull,
                        FolderTitle = targetTitle,
                        TotalChannelsCount = validChannels.Count,
                        UserFoldersCount = userFoldersCount,
                        FolderLimit = folderLimit,
                        IsSlotsFull = true,
                        Message = fullMsg
                    };
                }

                if (validChannels.Count == 0)
                {
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.NoChannelsYet,
                        FolderTitle = targetTitle,
                        TotalChannelsCount = 0,
                        UserFoldersCount = userFoldersCount,
                        FolderLimit = folderLimit,
                        IsSlotsFull = false,
                        Message = $"В базе пока нет созданных каналов. Папка «{targetTitle}» будет создана при появлении первого канала."
                    };
                }

                var usedIds = new HashSet<int>(filters.Where(f => f != null && f.ID > 0).Select(f => f!.ID));
                int newFilterId = 2;
                while (usedIds.Contains(newFilterId))
                {
                    newFilterId++;
                }

                var newFilter = new TL.DialogFilter
                {
                    flags = 0,
                    id = newFilterId,
                    title = new TL.TextWithEntities
                    {
                        text = targetTitle,
                        entities = Array.Empty<TL.MessageEntity>()
                    },
                    pinned_peers = Array.Empty<TL.InputPeer>(),
                    include_peers = Array.Empty<TL.InputPeer>(),
                    exclude_peers = Array.Empty<TL.InputPeer>()
                };

                var createResult = await UpdateDialogFilterWithFallbackAsync(
                    newFilter,
                    new List<TL.InputPeer>(),
                    validChannels,
                    validChannels.Count,
                    targetTitle,
                    userFoldersCount,
                    folderLimit,
                    isSlotsLikelyFull,
                    isBackgroundStartupOrCreate);

                if (createResult.Status == TelegramFolderSyncStatus.Success)
                {
                    _folderStartupSyncCompleted = true;
                    _lastFolderWarningKey = null;
                }
                return createResult;
            }
            finally
            {
                _telegramFolderSyncLock.Release();
            }
        }

        private async Task<TelegramFolderSyncResult> UpdateDialogFilterWithFallbackAsync(
            TL.DialogFilter targetFilter,
            List<TL.InputPeer> baseIncludePeers,
            List<TelegramChannel> channelsToAdd,
            int totalDbChannelsCount,
            string targetTitle,
            int userFoldersCount,
            int folderLimit,
            bool isSlotsLikelyFull,
            bool isBackgroundStartupOrCreate)
        {
            if (_client == null)
            {
                return new TelegramFolderSyncResult
                {
                    Status = TelegramFolderSyncStatus.NotAuthorized,
                    FolderTitle = targetTitle,
                    Message = "Клиент Telegram не подключен."
                };
            }

            List<TelegramChannel> activeBatch = channelsToAdd.ToList();

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (activeBatch.Count == 0)
                {
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.Success,
                        FolderTitle = targetTitle,
                        AddedCount = 0,
                        TotalChannelsCount = totalDbChannelsCount,
                        UserFoldersCount = userFoldersCount,
                        FolderLimit = folderLimit,
                        IsSlotsFull = isSlotsLikelyFull,
                        Message = $"Активных доступных каналов для добавления в папку «{targetTitle}» не осталось."
                    };
                }

                var finalPeers = new List<TL.InputPeer>(baseIncludePeers);
                foreach (var ch in activeBatch)
                {
                    finalPeers.Add(new TL.InputPeerChannel(ch.ChannelId, ch.AccessHash));
                }

                var updatedFilter = new TL.DialogFilter
                {
                    flags = targetFilter.flags,
                    id = targetFilter.id,
                    title = targetFilter.title ?? new TL.TextWithEntities
                    {
                        text = targetTitle,
                        entities = Array.Empty<TL.MessageEntity>()
                    },
                    emoticon = targetFilter.emoticon,
                    color = targetFilter.color,
                    pinned_peers = targetFilter.pinned_peers ?? Array.Empty<TL.InputPeer>(),
                    include_peers = finalPeers.ToArray(),
                    exclude_peers = targetFilter.exclude_peers ?? Array.Empty<TL.InputPeer>()
                };

                try
                {
                    BeginBackgroundRpc();
                    try
                    {
                        await _client.Messages_UpdateDialogFilter(targetFilter.id, updatedFilter);
                    }
                    finally
                    {
                        EndBackgroundRpc();
                    }

                    string addedList = string.Join(", ", activeBatch.Select(ch =>
                        $"«{ch.Title}» (ID={ch.ChannelId}, тип={ch.ChannelType}{(ch.IsPrimary ? ", основной" : string.Empty)})"));
                    var pinnedIdsSet = new HashSet<long>(
                        (targetFilter.pinned_peers ?? Array.Empty<TL.InputPeer>())
                        .OfType<TL.InputPeerChannel>()
                        .Select(p => p.channel_id));
                    var excludedIdsSet = new HashSet<long>(
                        (targetFilter.exclude_peers ?? Array.Empty<TL.InputPeer>())
                        .OfType<TL.InputPeerChannel>()
                        .Select(p => p.channel_id));
                    int alreadyPinnedCount = activeBatch.Count(ch => pinnedIdsSet.Contains(ch.ChannelId));
                    int inExcludedCount = activeBatch.Count(ch => excludedIdsSet.Contains(ch.ChannelId));

                    AppLogger.Info(
                        "TelegramService",
                        $"[TelegramFolder] В папку «{targetTitle}» (ID: {targetFilter.id}) добавлено каналов: {activeBatch.Count} [{addedList}] " +
                        $"(include: {baseIncludePeers.Count}->{finalPeers.Count}, pinned: {targetFilter.pinned_peers?.Length ?? 0}, exclude: {targetFilter.exclude_peers?.Length ?? 0}, " +
                        $"flags: {targetFilter.flags}, в БД: {totalDbChannelsCount}, из них в pinned: {alreadyPinnedCount}, в exclude: {inExcludedCount}).");
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.Success,
                        FolderTitle = targetTitle,
                        AddedCount = activeBatch.Count,
                        TotalChannelsCount = totalDbChannelsCount,
                        UserFoldersCount = userFoldersCount,
                        FolderLimit = folderLimit,
                        IsSlotsFull = isSlotsLikelyFull,
                        Message = $"В папку «{targetTitle}» успешно добавлено каналов: {activeBatch.Count}."
                    };
                }
                catch (TL.RpcException rpcEx) when (rpcEx.Code == 420)
                {
                    TriggerBackgroundFloodWait(rpcEx.X, $"обновление папки Telegram '{targetTitle}'");
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.FloodWait,
                        FolderTitle = targetTitle,
                        Message = $"Telegram временно ограничил запросы (FLOOD_WAIT {rpcEx.X} сек)."
                    };
                }
                catch (TL.RpcException rpcEx) when (rpcEx.Message.Contains("DIALOG_FILTERS_TOO_MANY", StringComparison.OrdinalIgnoreCase) ||
                                                     rpcEx.Message.Contains("FILTERS_TOO_MANY", StringComparison.OrdinalIgnoreCase))
                {
                    string fullMsg = $"Достигнут лимит папок Telegram ({userFoldersCount} из {folderLimit}). Освободите одну папку в Telegram или укажите точное имя уже существующей папки.";
                    AppLogger.Warn("TelegramService", $"[TelegramFolder] {fullMsg}");
                    if (isBackgroundStartupOrCreate)
                    {
                        _folderStartupSyncCompleted = true;
                        EmitFolderWarningOnce($"full:{targetTitle}", fullMsg, isError: false);
                    }
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.FolderSlotsFull,
                        FolderTitle = targetTitle,
                        UserFoldersCount = userFoldersCount,
                        FolderLimit = folderLimit,
                        IsSlotsFull = true,
                        Message = fullMsg
                    };
                }
                catch (TL.RpcException rpcEx) when (rpcEx.Message.Contains("PEERS_TOO_MUCH", StringComparison.OrdinalIgnoreCase))
                {
                    string peersMsg = $"Папка «{targetTitle}» достигла лимита чатов внутри одной папки Telegram (обычно 100, с Premium — 200).";
                    AppLogger.Warn("TelegramService", $"[TelegramFolder] {peersMsg}");
                    if (isBackgroundStartupOrCreate)
                    {
                        _folderStartupSyncCompleted = true;
                        EmitFolderWarningOnce($"peers:{targetTitle}", peersMsg, isError: false);
                    }
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.PeersLimitReached,
                        FolderTitle = targetTitle,
                        Message = peersMsg
                    };
                }
                catch (TL.RpcException rpcEx) when (attempt == 0 &&
                                                     (rpcEx.Message.Contains("CHANNEL_INVALID", StringComparison.OrdinalIgnoreCase) ||
                                                      rpcEx.Message.Contains("CHANNEL_PRIVATE", StringComparison.OrdinalIgnoreCase) ||
                                                      rpcEx.Message.Contains("PEER_ID_INVALID", StringComparison.OrdinalIgnoreCase)))
                {
                    // Если в базе остался канал, вручную удалённый пользователем в Telegram, фильтруем только живые и пробуем ещё раз
                    AppLogger.Warn("TelegramService", $"[TelegramFolder] Обнаружен недоступный канал при обновлении папки «{targetTitle}» ({rpcEx.Message}). Проверка живых каналов...");
                    try
                    {
                        BeginBackgroundRpc();
                        TL.Messages_Chats? chats;
                        try
                        {
                            chats = await _client.Messages_GetAllChats();
                        }
                        finally
                        {
                            EndBackgroundRpc();
                        }

                        if (chats != null)
                        {
                            activeBatch = activeBatch
                                .Where(ch => chats.chats.TryGetValue(ch.ChannelId, out var obj) && obj is TL.Channel tlCh && !tlCh.flags.HasFlag(TL.Channel.Flags.left))
                                .ToList();
                            continue;
                        }
                    }
                    catch { }

                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.Error,
                        FolderTitle = targetTitle,
                        Message = $"Не удалось обновить папку «{targetTitle}»: {rpcEx.Message}"
                    };
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("TelegramService", $"[TelegramFolder] Ошибка обновления папки «{targetTitle}»: {ex.Message}");
                    return new TelegramFolderSyncResult
                    {
                        Status = TelegramFolderSyncStatus.Error,
                        FolderTitle = targetTitle,
                        Message = $"Ошибка при обновлении папки «{targetTitle}»: {ex.Message}"
                    };
                }
            }

            return new TelegramFolderSyncResult
            {
                Status = TelegramFolderSyncStatus.Error,
                FolderTitle = targetTitle,
                Message = $"Не удалось обновить папку «{targetTitle}»."
            };
        }

        #endregion


        private bool IsPrefetchAudioFile(string? fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            string ext = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext)) return false;

            string raw = _currentSettings.Server.CustomAudioPrefetchExtensions ?? string.Empty;
            var cached = _cachedAudioPrefetchExt;
            if (cached == null || !string.Equals(cached.Item1, raw, StringComparison.Ordinal))
            {
                cached = Tuple.Create(raw, ServerSettings.BuildEffectiveExtensionSet(ServerSettings.DefaultAudioPrefetchExtensions, raw));
                _cachedAudioPrefetchExt = cached;
            }
            return cached.Item2.Contains(ext);
        }

        private bool IsPrefetchVideoFile(string? fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            string ext = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext)) return false;

            string raw = _currentSettings.Server.CustomVideoPrefetchExtensions ?? string.Empty;
            var cached = _cachedVideoPrefetchExt;
            if (cached == null || !string.Equals(cached.Item1, raw, StringComparison.Ordinal))
            {
                cached = Tuple.Create(raw, ServerSettings.BuildEffectiveExtensionSet(ServerSettings.DefaultVideoPrefetchExtensions, raw));
                _cachedVideoPrefetchExt = cached;
            }
            return cached.Item2.Contains(ext);
        }

        private int ResolvePrefetchWindowMb(string? fileName)
        {
            bool isAudio = IsPrefetchAudioFile(fileName);
            bool isVideo = IsPrefetchVideoFile(fileName);
            int audioWindowMb = Math.Clamp(_currentSettings.Server.AudioPrefetchWindowMb, 1, 100);
            int videoWindowMb = Math.Clamp(_currentSettings.Server.StreamingPrefetchWindowMb, 5, 200);
            int otherWindowMb = Math.Clamp(_currentSettings.Server.OtherFilesPrefetchWindowMb, 0, 100);

            if (isAudio && isVideo) return Math.Max(audioWindowMb, videoWindowMb);
            if (isVideo) return videoWindowMb;
            if (isAudio) return audioWindowMb;
            return otherWindowMb;
        }

        #region Background Tasks Monitoring & Pause API

        private static string ExtractFolderDisplayPath(string? rawCaptionPath, string? originalFilePath)
        {
            string candidate = string.Empty;
            if (!string.IsNullOrWhiteSpace(rawCaptionPath))
            {
                string trimmed = rawCaptionPath.Trim();
                if (trimmed.StartsWith("🟢")) trimmed = trimmed.Substring(2).Trim();
                else if (trimmed.StartsWith("🗑️")) trimmed = trimmed.Substring(2).Trim();

                int nlIdx = trimmed.IndexOf('\n');
                if (nlIdx >= 0) trimmed = trimmed.Substring(0, nlIdx).Trim();

                if (trimmed.StartsWith("/"))
                {
                    int lastSlash = trimmed.LastIndexOf('/');
                    candidate = lastSlash > 0 ? trimmed.Substring(0, lastSlash) : "/";
                }
            }

            if (string.IsNullOrEmpty(candidate) && !string.IsNullOrWhiteSpace(originalFilePath))
            {
                string? dir = Path.GetDirectoryName(originalFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    candidate = dir.Replace('\\', '/');
                }
            }

            return string.IsNullOrWhiteSpace(candidate) ? "/" : candidate;
        }

        private void UpdateActiveUploadProgress(long uploadTrackId, long pos, long total)
        {
            if (uploadTrackId <= 0 || !_activeUploads.TryGetValue(uploadTrackId, out var entry) || entry.IsStopped)
            {
                return;
            }

            var now = DateTime.UtcNow;
            long clampedPos = Math.Max(Volatile.Read(ref entry.TransferredBytes), pos);
            Volatile.Write(ref entry.TransferredBytes, clampedPos);

            double elapsed = (now - entry.LastSpeedSampleUtc).TotalSeconds;
            if (elapsed >= 0.4)
            {
                long diff = clampedPos - entry.LastSpeedSampleBytes;
                if (diff >= 0)
                {
                    double instant = diff / elapsed;
                    entry.BytesPerSecond = entry.BytesPerSecond <= 0 ? instant : (entry.BytesPerSecond * 0.65 + instant * 0.35);
                }
                entry.LastSpeedSampleBytes = clampedPos;
                entry.LastSpeedSampleUtc = now;
            }
        }

        public bool IsTaskPaused(BackgroundTaskKind kind)
        {
            return kind switch
            {
                BackgroundTaskKind.Captions => _captionsPauseGate.IsPaused,
                BackgroundTaskKind.VirtualForwards => _virtualForwardsPauseGate.IsPaused,
                BackgroundTaskKind.Deletions => _deletionsPauseGate.IsPaused,
                BackgroundTaskKind.ChannelMigrations => _migrationsPauseGate.IsPaused,
                BackgroundTaskKind.Uploads => _uploadsPauseGate.IsPaused,
                BackgroundTaskKind.Downloads => _downloadsPauseGate.IsPaused,
                _ => false
            };
        }

        public bool AreAllPausableTasksPaused()
        {
            return _captionsPauseGate.IsPaused &&
                   _virtualForwardsPauseGate.IsPaused &&
                   _deletionsPauseGate.IsPaused &&
                   _migrationsPauseGate.IsPaused &&
                   _uploadsPauseGate.IsPaused &&
                   _downloadsPauseGate.IsPaused;
        }

        public void SetTaskPaused(BackgroundTaskKind kind, bool paused)
        {
            switch (kind)
            {
                case BackgroundTaskKind.Captions:
                    _captionsPauseGate.SetPaused(paused);
                    if (!paused) TriggerCaptionQueueProcessing();
                    break;
                case BackgroundTaskKind.VirtualForwards:
                    _virtualForwardsPauseGate.SetPaused(paused);
                    if (!paused) TriggerVirtualForwardProcessing();
                    break;
                case BackgroundTaskKind.Deletions:
                    _deletionsPauseGate.SetPaused(paused);
                    if (!paused) TriggerDeletionQueueProcessing();
                    break;
                case BackgroundTaskKind.ChannelMigrations:
                    _migrationsPauseGate.SetPaused(paused);
                    if (!paused) TriggerChannelMigrationProcessing();
                    break;
                case BackgroundTaskKind.Uploads:
                    _uploadsPauseGate.SetPaused(paused);
                    break;
                case BackgroundTaskKind.Downloads:
                    _downloadsPauseGate.SetPaused(paused);
                    if (paused) _workerPool?.Pause();
                    else _workerPool?.Resume();
                    break;
            }

            AppLogger.Info("TelegramService", $"[BackgroundTasks] Задача {kind}: {(paused ? "поставлена на паузу" : "возобновлена")}.");
        }

        public void SetAllBackgroundTasksPaused(bool paused)
        {
            SetTaskPaused(BackgroundTaskKind.Captions, paused);
            SetTaskPaused(BackgroundTaskKind.VirtualForwards, paused);
            SetTaskPaused(BackgroundTaskKind.Deletions, paused);
            SetTaskPaused(BackgroundTaskKind.ChannelMigrations, paused);
            SetTaskPaused(BackgroundTaskKind.Uploads, paused);
            SetTaskPaused(BackgroundTaskKind.Downloads, paused);
        }

        public BackgroundTasksSnapshot GetBackgroundTasksSnapshot()
        {
            var dbCounts = _repository != null
                ? _repository.GetBackgroundQueueCounts()
                : new BackgroundQueueCounts();

            var now = DateTime.UtcNow;
            var (writeDelayMs, writeDecaySec, writeNextDelayMs, writeSendCount, writeCaptionCount, writeResetUtc) = GetWriteHourlyRateTierInfo(
                now,
                out int writeHourlyCount);

            var (forwardDelayMs, forwardDecaySec, forwardNextDelayMs, forwardResetUtc) = GetForwardHourlyRateTierInfo(
                now,
                out int forwardHourlyCount);

            GetDeleteHourlyStats(now, out int deleteRpcCount, out int deleteMessageCount, out DateTime? deleteResetUtc);
            int downloadChunkCount = GetDownloadHourlyStats(now, out DateTime? downloadResetUtc);

            var activeFloods = GetActiveFloodBannerStates();

            var uploads = _activeUploads
                .OrderBy(kv => kv.Key)
                .Select(kv =>
                {
                    var u = kv.Value;
                    long tx = Volatile.Read(ref u.TransferredBytes);
                    string status = _uploadsPauseGate.IsPaused && !u.IsActive
                        ? "На паузе"
                        : (u.IsActive ? "Отправка" : "Ожидает в очереди");
                    return new ActiveTransferSnapshot
                    {
                        FileName = u.FileName,
                        FolderPath = u.FolderPath,
                        TransferredBytes = tx,
                        TotalBytes = u.TotalBytes,
                        BytesPerSecond = u.IsActive ? u.BytesPerSecond : 0,
                        IsActive = u.IsActive,
                        StatusText = status
                    };
                })
                .ToList();

            var downloads = new List<ActiveTransferSnapshot>();
            var poolSnaps = _workerPool?.GetActiveDownloadSnapshots();
            if (poolSnaps != null)
            {
                foreach (var snap in poolSnaps)
                {
                    long tx = 0;
                    long total = snap.TotalBytes;
                    if (_networkAudits.TryGetValue((snap.ChannelId, snap.MessageId), out var audit))
                    {
                        tx = Math.Min(audit.NetworkBytes, total > 0 ? total : audit.NetworkBytes);
                        if (total <= 0) total = audit.FileSize;
                    }

                    string folderPath = "/";
                    if (!string.IsNullOrWhiteSpace(snap.FullVirtualPath))
                    {
                        string normalized = snap.FullVirtualPath.Replace('\\', '/');
                        int lastSlash = normalized.LastIndexOf('/');
                        folderPath = lastSlash > 0 ? normalized.Substring(0, lastSlash) : "/";
                    }

                    bool isActive = snap.ActiveChunkCount > 0;
                    string status = _downloadsPauseGate.IsPaused && !isActive
                        ? "На паузе"
                        : (isActive ? $"Скачивание ({snap.ActiveChunkCount} пот.)" : $"В очереди ({snap.WaitingChunkCount} ч.)");

                    downloads.Add(new ActiveTransferSnapshot
                    {
                        FileName = snap.FileName,
                        FolderPath = folderPath,
                        TransferredBytes = tx,
                        TotalBytes = total,
                        BytesPerSecond = 0,
                        IsActive = isActive,
                        StatusText = status
                    });
                }
            }

            int uploadsCount = Math.Max(uploads.Count, Math.Max(0, _pendingUploadsCount));

            return new BackgroundTasksSnapshot
            {
                CaptionsCount = dbCounts.CaptionsCount,
                VirtualForwardsCount = dbCounts.VirtualForwardsCount,
                DeletionsCount = dbCounts.DeletionsCount,
                ChannelMigrationsCount = dbCounts.ChannelMigrationsCount,
                UploadsCount = uploadsCount,
                DownloadsCount = downloads.Count,
                ActiveFloodsCount = activeFloods.Count,

                IsCaptionsPaused = _captionsPauseGate.IsPaused,
                IsVirtualForwardsPaused = _virtualForwardsPauseGate.IsPaused,
                IsDeletionsPaused = _deletionsPauseGate.IsPaused,
                IsChannelMigrationsPaused = _migrationsPauseGate.IsPaused,
                IsUploadsPaused = _uploadsPauseGate.IsPaused,
                IsDownloadsPaused = _downloadsPauseGate.IsPaused,
                AreAllBackgroundPaused = AreAllPausableTasksPaused(),

                WriteHourlyCount = writeHourlyCount,
                WriteHourlyLimit = HourlyRateReferenceLimit,
                WriteSendCount = writeSendCount,
                WriteCaptionCount = writeCaptionCount,
                WriteDelayMs = writeDelayMs,
                WriteDecaySeconds = writeDecaySec,
                WriteNextDelayMs = writeNextDelayMs,
                WriteWindowResetUtc = writeResetUtc,
                IsWriteCapPaused = writeHourlyCount >= UploadHourlyCapThreshold && writeResetUtc.HasValue && writeResetUtc.Value > now,
                IsCaptionCapPaused = writeHourlyCount >= CaptionHourlyCapThreshold && writeResetUtc.HasValue && writeResetUtc.Value > now,
                IsCaptionsYieldingToUploads = dbCounts.CaptionsCount > 0 && !_captionsPauseGate.IsPaused && (_isCaptionYieldedToUploads || IsUploadBusyForCaptionYield(now, out _)),

                ForwardHourlyCount = forwardHourlyCount,
                ForwardHourlyLimit = ForwardHourlyRateReferenceLimit,
                ForwardDelayMs = forwardDelayMs,
                ForwardDecaySeconds = forwardDecaySec,
                ForwardNextDelayMs = forwardNextDelayMs,
                ForwardWindowResetUtc = forwardResetUtc,
                IsForwardCapPaused = forwardHourlyCount >= ForwardHourlyCapThreshold && forwardResetUtc.HasValue && forwardResetUtc.Value > now,

                DeleteRpcCount = deleteRpcCount,
                DeleteMessageCount = deleteMessageCount,
                DeleteWindowResetUtc = deleteResetUtc,

                DownloadChunkCount = downloadChunkCount,
                DownloadWindowResetUtc = downloadResetUtc,

                ActiveFloods = activeFloods,
                Uploads = uploads,
                Downloads = downloads
            };
        }

        #endregion

        public void Dispose()
        {
            try
            {
                AppLogger.OnWTelegramLog -= HandleWTelegramLog;
            }
            catch { }
            try
            {
                System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            }
            catch { }
            try
            {
                System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            }
            catch { }
            try
            {
                lock (_reconnectWaitLock)
                {
                    _reconnectWaitCts?.Cancel();
                    _reconnectWaitCts?.Dispose();
                    _reconnectWaitCts = null;
                }
            }
            catch { }
            try
            {
                _deletionQueueCts?.Cancel();
                _deletionQueueCts?.Dispose();
                _deletionQueueCts = null;
            }
            catch { }
            try
            {
                _migrationQueueCts?.Cancel();
                _migrationQueueCts?.Dispose();
                _migrationQueueCts = null;
            }
            catch { }
            try
            {
                _virtualForwardQueueCts?.Cancel();
                _virtualForwardQueueCts?.Dispose();
                _virtualForwardQueueCts = null;
            }
            catch { }
            try
            {
                _workerPool?.Dispose();
                _workerPool = null;
            }
            catch { }
            try
            {
                _client?.Dispose();
                _client = null;
            }
            catch { }
            FlushPersistedRateState();
            _floodLock?.Dispose();
            _uploadSemaphore?.Dispose();
            _channelDeleteSemaphore?.Dispose();
        }
    }
}
