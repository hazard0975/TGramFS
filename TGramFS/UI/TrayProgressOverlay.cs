using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using TGramFS.Services;

namespace TGramFS.UI
{
    public enum TransferDirection
    {
        Upload,
        Download
    }

    /// <summary>
    /// Интерактивный всплывающий HUD-виджет для отображения живого прогресса передачи данных
    /// (выгрузка в Telegram или скачивание/кэширование из Telegram) при активности или наведении на трей.
    /// </summary>
    public class TrayProgressOverlay : Form
    {
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;

        #region Win32 Fullscreen Detection

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE pquns);

        private enum QUERY_USER_NOTIFICATION_STATE
        {
            QUNS_NOT_PRESENT = 1,
            QUNS_BUSY = 2,
            QUNS_RUNNING_D3D_FULL_SCREEN = 3,
            QUNS_PRESENTATION_MODE = 4,
            QUNS_ACCEPTS_NOTIFICATIONS = 5,
            QUNS_QUIET_TIME = 6,
            QUNS_APP = 7
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        /// <summary>
        /// Проверяет, активно ли полноэкранное приложение (просмотр фильма, игра, презентация).
        /// В полноэкранном режиме оверлей подавляется и не всплывает поверх видео.
        /// </summary>
        public static bool IsFullScreenAppRunning()
        {
            try
            {
                // 1. Проверка через Shell API (игры, медиаплееры в полноэкранном режиме, презентации)
                if (SHQueryUserNotificationState(out var state) == 0) // S_OK
                {
                    if (state == QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN ||
                        state == QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE ||
                        state == QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY)
                    {
                        return true;
                    }
                }

                // 2. Геометрическая проверка переднего активного окна (браузеры в режиме F11, плееры VLC, MPC-HC, PotPlayer)
                var foreground = GetForegroundWindow();
                if (foreground != IntPtr.Zero)
                {
                    var sb = new StringBuilder(256);
                    GetClassName(foreground, sb, 256);
                    string className = sb.ToString();

                    // Исключаем рабочий стол и панель задач Windows
                    if (className is not "Progman" and not "WorkerW" and not "Shell_TrayWnd")
                    {
                        if (GetWindowRect(foreground, out var rect))
                        {
                            var screen = Screen.FromHandle(foreground);
                            if (screen != null)
                            {
                                // Окно развернуто на весь экран без границ (покрывает монитор целиком)
                                if (rect.Left <= screen.Bounds.Left &&
                                    rect.Top <= screen.Bounds.Top &&
                                    rect.Right >= screen.Bounds.Right &&
                                    rect.Bottom >= screen.Bounds.Bottom)
                                {
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // При ошибках системных вызовов не прерываем работу UI
            }

            return false;
        }

        #endregion

        private readonly System.Windows.Forms.Timer _updateTimer;
        private readonly System.Windows.Forms.Timer _hideCheckTimer;
        private readonly System.Windows.Forms.Timer _completionTimer;
        private readonly System.Windows.Forms.Timer _floodCountdownTimer;
        private readonly SynchronizationContext? _syncContext;

        public bool AutoShowOverlay { get; set; } = true;
        public Func<OverlayRestrictionSnapshot>? RestrictionStateProvider { get; set; }
        public event Action? OnFloodCountdownExpired;
        public event Action<BackgroundTaskKind>? OnOverlayClicked;

        private sealed class ActiveFloodSlot
        {
            public FloodWaitScope Scope { get; set; }
            public bool IsUploadStopped { get; set; }
            public bool IsDownload { get; set; }
            public bool IsPremiumWait { get; set; }
            public DateTime WaitUntilUtc { get; set; }
            public DateTime ShownAtUtc { get; set; }
            public int InitialSeconds { get; set; }
            public string FileName { get; set; } = string.Empty;
        }

        private const double FloodRotationIntervalSeconds = 5.0;
        private const double FloodResumeGraceSeconds = 1.5;
        private readonly Dictionary<FloodWaitScope, ActiveFloodSlot> _activeFloods = new();
        private readonly Dictionary<FloodWaitScope, DateTime> _suppressedFloodUntilUtc = new();
        private FloodWaitScope? _displayedFloodScope = null;
        private DateTime _lastFloodRotationUtc = DateTime.MinValue;

        private TransferDirection _direction = TransferDirection.Upload;
        private string _currentFileName = string.Empty;
        private long _currentBytes = 0;
        private long _totalBytes = 0;
        private int _queueCount = 0;
        private bool _isTransferring = false;
        private bool _isFinalizing = false;
        private bool _isCompleted = false;
        private bool _isMetadata = false;
        private bool _isFloodRecovered = false;
        private bool _isFloodRecoveredIsPremium = false;
        private readonly record struct TransferSpeedKey(TransferDirection Direction, string FileName);

        private sealed class TransferSpeedState
        {
            public DateTime LastCalcTimeUtc { get; set; }
            public long LastBytes { get; set; }
            public long MaxBytes { get; set; }
            public double BytesPerSecond { get; set; }
            public DateTime LastSeenUtc { get; set; }
            public bool HasSpeedSample { get; set; }
            public bool NeedsRebase { get; set; }
        }

        private const double InitialSpeedSampleMinSeconds = 0.85;
        private const double RegularSpeedSampleMinSeconds = 0.5;
        private const double StaleSpeedGapSeconds = 3.5;
        private const double SpeedStateRetentionSeconds = 30.0;
        private readonly Dictionary<TransferSpeedKey, TransferSpeedState> _speedStates = new();
        private double _bytesPerSecond = 0;
        private DateTime _lastProgressUpdateTime = DateTime.UtcNow;
        private const double MetadataCompletedRetentionMinutes = 30.0;
        private const int MaxMetadataCompletedEntries = 200;
        private readonly Dictionary<string, DateTime> _completedMetadataFiles = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _marqueeStartTime = DateTime.UtcNow;
        private string _marqueeLastFileName = string.Empty;
        private long _transferCallbackSeq = 0;
        private long _lastUploadTerminalSeq = 0;
        private long _lastDownloadTerminalSeq = 0;

        private UploadRateLimitState? _uploadRateWarning;
        private UploadRateLimitState? _activeCapWaitState;
        private bool _isRateWaitActive = false;
        private DateTime _rateWaitUntilUtc = DateTime.MinValue;
        private int _rateWaitInitialSeconds = 0;
        private readonly System.Windows.Forms.Timer _restrictionWatchdogTimer;

        private readonly System.Windows.Forms.Timer _captionNoticeTimer;
        private CaptionRateNoticeState? _captionRateNotice;
        private bool _isCaptionNoticeActive = false;

        private sealed class ActiveBackgroundForwardSlot
        {
            public BackgroundForwardOperationKind Kind { get; set; }
            public VirtualForwardProgressState State { get; set; } = null!;
            public DateTime CompletedExpiresAtUtc { get; set; } = DateTime.MaxValue;
        }

        private readonly Dictionary<BackgroundForwardOperationKind, ActiveBackgroundForwardSlot> _backgroundForwardSlots = new();
        private BackgroundForwardOperationKind? _displayedBackgroundForwardKind = null;
        private DateTime _lastBackgroundForwardRotationUtc = DateTime.MinValue;
        private readonly System.Windows.Forms.Timer _backgroundForwardTimer;
        private static readonly CultureInfo RuNumberCulture = CultureInfo.GetCultureInfo("ru-RU");

        private const int BaseWidth = 396;
        private const int BaseHeight = 96;
        private const int BasePaddingX = 12;
        private const int BaseTitleY = 10;
        private const int BaseNameY = 28;
        private const int BaseBarY = 52;
        private const int BaseBarHeight = 8;
        private const int BaseStatsY = 68;
        private const int BaseCornerRadius = 8;
        private const int BaseBarCornerRadius = 4;
        private const int BaseMinFillWidth = 8;
        private const int BaseScreenMargin = 16;
        private const float BaseScrollSpeedPxPerSec = 32f;
        private const float BaseMarqueeEndGap = 8f;

        private float _currentDpiScale = 1.0f;

        public TrayProgressOverlay()
        {
            _syncContext = SynchronizationContext.Current;

            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            UpdateStyles();

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(30, 41, 59); // Slate 800
            Cursor = Cursors.Hand;
            MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    OnOverlayClicked?.Invoke(ResolveDisplayedTaskKind());
                }
            };

            // Принудительно создаем дескриптор Win32 HWND и сразу масштабируем форму под текущий DPI
            if (!IsHandleCreated)
            {
                CreateHandle();
            }
            ApplyDpiScale(GetDpiScale());

            _updateTimer = new System.Windows.Forms.Timer { Interval = 35 };
            _updateTimer.Tick += (s, e) => Invalidate();

            _hideCheckTimer = new System.Windows.Forms.Timer { Interval = 200 };
            _hideCheckTimer.Tick += HideCheckTimer_Tick;

            _completionTimer = new System.Windows.Forms.Timer { Interval = 1400 };
            _completionTimer.Tick += (s, e) =>
            {
                AppLogger.Info("TrayProgressOverlay", $"_completionTimer Tick! _isTransferring={_isTransferring}, _isCompleted={_isCompleted}, Visible={Visible}");
                _completionTimer.Stop();
                var now = DateTime.UtcNow;
                if (PruneExpiredFloodSlots(now, out _, out _, out _))
                {
                    OnFloodCountdownExpired?.Invoke();
                }

                if (!_isTransferring)
                {
                    _isCompleted = false;
                    _isFinalizing = false;
                    _isMetadata = false;
                    _isFloodRecovered = false;
                    _isFloodRecoveredIsPremium = false;
                    _currentFileName = string.Empty;

                    RestoreNextActiveOverlayAfterForeground(now);
                    if (!Visible)
                    {
                        AppLogger.Info("TrayProgressOverlay", "Оверлей успешно скрыт по завершению таймаута.");
                    }
                }
            };

            _floodCountdownTimer = new System.Windows.Forms.Timer { Interval = 500 };
            _floodCountdownTimer.Tick += FloodCountdownTimer_Tick;

            _captionNoticeTimer = new System.Windows.Forms.Timer { Interval = 3800 };
            _captionNoticeTimer.Tick += (s, e) =>
            {
                _captionNoticeTimer.Stop();
                _isCaptionNoticeActive = false;
                _captionRateNotice = null;
                if (!_isTransferring && !_isCompleted && !_isFloodRecovered)
                {
                    RestoreNextActiveOverlayAfterForeground(DateTime.UtcNow);
                }
                else
                {
                    Invalidate();
                }
            };

            _backgroundForwardTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _backgroundForwardTimer.Tick += BackgroundForwardTimer_Tick;

            _restrictionWatchdogTimer = new System.Windows.Forms.Timer { Interval = 5000 };
            _restrictionWatchdogTimer.Tick += RestrictionWatchdogTimer_Tick;
            _restrictionWatchdogTimer.Start();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Подавляем системную заливку фона Windows, чтобы не было черного экрана
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        /// <summary>
        /// Попытка показать оверлей с проверкой отсутствия активного полноэкранного режима (фильм, игра)
        /// </summary>
        private bool TryShowOverlay()
        {
            if (IsFullScreenAppRunning())
            {
                // Полноэкранный режим: подавляем появление оверлея
                return false;
            }

            if (!Visible)
            {
                PositionNearTray();
                Show();
                EnsureTopMost();
                _updateTimer.Start();
                _hideCheckTimer.Start();
            }

            return true;
        }

        private void EnsureTopMost()
        {
            if (IsHandleCreated)
            {
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
        }

        private BackgroundTaskKind ResolveDisplayedTaskKind()
        {
            bool isForegroundTransferActive = _isTransferring || _isCompleted || _isFloodRecovered;
            if (_isFloodRecovered)
            {
                return BackgroundTaskKind.Limits;
            }

            if (_isTransferring || _isCompleted)
            {
                return _direction == TransferDirection.Download
                    ? BackgroundTaskKind.Downloads
                    : BackgroundTaskKind.Uploads;
            }

            var activeFloodSlot = !isForegroundTransferActive
                ? GetCurrentDisplayedFloodSlot(out _, out _)
                : null;
            if (activeFloodSlot != null)
            {
                return activeFloodSlot.Scope switch
                {
                    FloodWaitScope.Caption => BackgroundTaskKind.Captions,
                    FloodWaitScope.Forward => (!_backgroundForwardSlots.ContainsKey(BackgroundForwardOperationKind.VirtualCopy)
                        && _backgroundForwardSlots.ContainsKey(BackgroundForwardOperationKind.ChannelMigration))
                        ? BackgroundTaskKind.ChannelMigrations
                        : BackgroundTaskKind.VirtualForwards,
                    FloodWaitScope.Upload => BackgroundTaskKind.Uploads,
                    FloodWaitScope.Download => BackgroundTaskKind.Downloads,
                    _ => BackgroundTaskKind.Limits
                };
            }

            if (_isRateWaitActive && _uploadRateWarning != null)
            {
                return _uploadRateWarning.IsForward
                    ? BackgroundTaskKind.VirtualForwards
                    : BackgroundTaskKind.Uploads;
            }

            if (_isCaptionNoticeActive && _captionRateNotice != null)
            {
                return BackgroundTaskKind.Captions;
            }

            var bgForwardSlot = GetCurrentDisplayedBackgroundForwardSlot(out _, out _);
            if (bgForwardSlot != null)
            {
                return bgForwardSlot.Kind == BackgroundForwardOperationKind.ChannelMigration
                    ? BackgroundTaskKind.ChannelMigrations
                    : BackgroundTaskKind.VirtualForwards;
            }

            return BackgroundTaskKind.Captions;
        }

        private static int GetFloodPriority(FloodWaitScope scope, bool isUploadStopped)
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

        private bool PruneExpiredFloodSlots(DateTime nowUtc, out FloodWaitScope lastFinishedScope, out bool lastFinishedWasStopped, out bool lastFinishedIsPremium)
        {
            lastFinishedScope = FloodWaitScope.General;
            lastFinishedWasStopped = false;
            lastFinishedIsPremium = false;
            if (_activeFloods.Count == 0) return false;

            var expired = _activeFloods.Values
                .Where(s => s.WaitUntilUtc <= nowUtc)
                .OrderByDescending(s => GetFloodPriority(s.Scope, s.IsUploadStopped))
                .ToList();

            if (expired.Count == 0) return false;

            lastFinishedScope = expired[0].Scope;
            lastFinishedWasStopped = expired[0].IsUploadStopped;
            lastFinishedIsPremium = expired[0].IsPremiumWait;
            foreach (var item in expired)
            {
                _activeFloods.Remove(item.Scope);
                if (_displayedFloodScope == item.Scope)
                {
                    _displayedFloodScope = null;
                }
            }
            return true;
        }

        private List<ActiveFloodSlot> GetOrderedActiveFloods()
        {
            return _activeFloods.Values
                .Where(s => s.WaitUntilUtc > DateTime.UtcNow)
                .OrderByDescending(s => GetFloodPriority(s.Scope, s.IsUploadStopped))
                .ThenByDescending(s => s.WaitUntilUtc)
                .ThenBy(s => (int)s.Scope)
                .ToList();
        }

        private void EnsureDisplayedFloodScope(DateTime nowUtc)
        {
            var ordered = GetOrderedActiveFloods();
            if (ordered.Count == 0)
            {
                _displayedFloodScope = null;
                return;
            }

            if (_displayedFloodScope == null || !ordered.Any(s => s.Scope == _displayedFloodScope.Value))
            {
                _displayedFloodScope = ordered[0].Scope;
                _lastFloodRotationUtc = nowUtc;
            }
        }

        private ActiveFloodSlot? GetCurrentDisplayedFloodSlot(out int index, out int totalCount)
        {
            var ordered = GetOrderedActiveFloods();
            totalCount = ordered.Count;
            if (totalCount == 0)
            {
                index = 0;
                _displayedFloodScope = null;
                return null;
            }

            if (_displayedFloodScope.HasValue)
            {
                int foundIdx = ordered.FindIndex(s => s.Scope == _displayedFloodScope.Value);
                if (foundIdx >= 0)
                {
                    index = foundIdx;
                    return ordered[foundIdx];
                }
            }

            _displayedFloodScope = ordered[0].Scope;
            index = 0;
            return ordered[0];
        }

        private bool HasActiveUploadHardStop(DateTime nowUtc)
        {
            return _activeFloods.Values.Any(s => s.IsUploadStopped && s.WaitUntilUtc > nowUtc);
        }

        private bool HasActiveHardStopForScope(FloodWaitScope scope, DateTime nowUtc)
        {
            return _activeFloods.TryGetValue(scope, out var slot) && slot.IsUploadStopped && slot.WaitUntilUtc > nowUtc;
        }

        private bool HasActiveQuotaCapWait(DateTime nowUtc)
        {
            return _activeCapWaitState != null &&
                   _activeCapWaitState.IsCapWait &&
                   _activeCapWaitState.IsWaitingNow &&
                   _activeCapWaitState.WaitUntilUtc.HasValue &&
                   _activeCapWaitState.WaitUntilUtc.Value > nowUtc;
        }

        private bool HasActiveQuotaCapBackgroundForward(DateTime nowUtc)
        {
            PruneExpiredBackgroundForwardSlots(nowUtc);
            return _backgroundForwardSlots.Values.Any(s => s.State.IsActive && s.State.IsQuotaCapPause);
        }

        private void SyncRestrictionsFromProvider(DateTime nowUtc)
        {
            if (RestrictionStateProvider == null)
            {
                if (_activeCapWaitState != null && (!HasActiveQuotaCapWait(nowUtc)))
                {
                    _activeCapWaitState = null;
                }
                return;
            }

            OverlayRestrictionSnapshot? snap;
            try
            {
                snap = RestrictionStateProvider();
            }
            catch
            {
                return;
            }
            if (snap == null) return;

            var expiredSuppressed = _suppressedFloodUntilUtc
                .Where(kv => kv.Value <= nowUtc)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var scope in expiredSuppressed)
            {
                _suppressedFloodUntilUtc.Remove(scope);
            }

            var serviceActiveScopes = new HashSet<FloodWaitScope>();
            foreach (var b in snap.Floods)
            {
                if (b.FloodWaitUntilUtc <= nowUtc) continue;
                serviceActiveScopes.Add(b.Scope);

                if (!b.IsUploadStopped &&
                    _suppressedFloodUntilUtc.TryGetValue(b.Scope, out var suppressedUntil) &&
                    b.FloodWaitUntilUtc <= suppressedUntil)
                {
                    continue;
                }
                _suppressedFloodUntilUtc.Remove(b.Scope);

                if (_activeFloods.TryGetValue(b.Scope, out var existing))
                {
                    bool upgradedFromPremiumToStandard = !b.IsPremiumWait && existing.IsPremiumWait;
                    if (upgradedFromPremiumToStandard)
                    {
                        existing.WaitUntilUtc = b.FloodWaitUntilUtc;
                        existing.InitialSeconds = Math.Max(1, b.InitialSeconds);
                        existing.IsPremiumWait = false;
                    }
                    else if (!b.IsPremiumWait || existing.IsPremiumWait)
                    {
                        if (b.FloodWaitUntilUtc > existing.WaitUntilUtc)
                        {
                            existing.WaitUntilUtc = b.FloodWaitUntilUtc;
                        }
                        existing.InitialSeconds = Math.Max(existing.InitialSeconds, Math.Max(1, b.InitialSeconds));
                    }

                    if (!b.IsPremiumWait)
                    {
                        existing.IsUploadStopped = existing.IsUploadStopped || b.IsUploadStopped;
                    }
                    else
                    {
                        existing.IsUploadStopped = existing.IsUploadStopped || (!existing.IsUploadStopped && b.IsUploadStopped);
                    }
                    existing.IsDownload = b.IsDownload && !existing.IsUploadStopped;
                    if (string.IsNullOrWhiteSpace(existing.FileName) && !string.IsNullOrWhiteSpace(b.FileName))
                    {
                        existing.FileName = b.FileName;
                    }
                }
                else
                {
                    _activeFloods[b.Scope] = new ActiveFloodSlot
                    {
                        Scope = b.Scope,
                        IsUploadStopped = b.IsUploadStopped,
                        IsDownload = b.IsDownload && !b.IsUploadStopped,
                        IsPremiumWait = b.IsPremiumWait,
                        WaitUntilUtc = b.FloodWaitUntilUtc,
                        ShownAtUtc = nowUtc,
                        InitialSeconds = Math.Max(1, b.InitialSeconds),
                        FileName = b.FileName ?? string.Empty
                    };
                }
            }

            var staleScopes = _activeFloods.Keys.Where(k => !serviceActiveScopes.Contains(k)).ToList();
            foreach (var scope in staleScopes)
            {
                _activeFloods.Remove(scope);
                if (_displayedFloodScope == scope)
                {
                    _displayedFloodScope = null;
                }
            }

            if (snap.QuotaCapWait != null &&
                snap.QuotaCapWait.IsCapWait &&
                snap.QuotaCapWait.IsWaitingNow &&
                snap.QuotaCapWait.WaitUntilUtc.HasValue &&
                snap.QuotaCapWait.WaitUntilUtc.Value > nowUtc)
            {
                _activeCapWaitState = snap.QuotaCapWait;
            }
            else
            {
                _activeCapWaitState = null;
                if (_isRateWaitActive && _uploadRateWarning is { IsCapWait: true })
                {
                    _isRateWaitActive = false;
                    _rateWaitUntilUtc = DateTime.MinValue;
                    _rateWaitInitialSeconds = 0;
                    _uploadRateWarning = null;
                }
            }

            void SyncActiveForwardSlot(BackgroundForwardOperationKind kind, VirtualForwardProgressState? state)
            {
                if (state != null && state.IsActive)
                {
                    _backgroundForwardSlots[kind] = new ActiveBackgroundForwardSlot
                    {
                        Kind = kind,
                        State = state,
                        CompletedExpiresAtUtc = DateTime.MaxValue
                    };
                }
            }
            SyncActiveForwardSlot(BackgroundForwardOperationKind.VirtualCopy, snap.VirtualForward);
            SyncActiveForwardSlot(BackgroundForwardOperationKind.ChannelMigration, snap.ChannelMigration);
        }

        private void RestoreNextActiveOverlayAfterForeground(DateTime nowUtc, bool syncFromProvider = true)
        {
            if (syncFromProvider)
            {
                SyncRestrictionsFromProvider(nowUtc);
            }

            if (PruneExpiredFloodSlots(nowUtc, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }

            if (_activeFloods.Count > 0)
            {
                EnsureDisplayedFloodScope(nowUtc);
                _floodCountdownTimer.Start();
                if (!Visible)
                {
                    TryShowOverlay();
                }
                if (Visible)
                {
                    EnsureTopMost();
                    _updateTimer.Start();
                    _hideCheckTimer.Start();
                    Invalidate();
                    Update();
                }
                return;
            }

            if (HasActiveQuotaCapWait(nowUtc) && _activeCapWaitState != null)
            {
                var cap = _activeCapWaitState;
                _uploadRateWarning = cap;
                _isRateWaitActive = true;
                _rateWaitUntilUtc = cap.WaitUntilUtc!.Value;
                _rateWaitInitialSeconds = Math.Max(1, cap.InitialWaitSeconds);
                _direction = TransferDirection.Upload;
                if (!string.IsNullOrWhiteSpace(cap.FileName))
                {
                    _currentFileName = cap.FileName;
                }
                _bytesPerSecond = 0;

                if (!Visible)
                {
                    TryShowOverlay();
                }
                if (Visible)
                {
                    EnsureTopMost();
                    _updateTimer.Start();
                    _hideCheckTimer.Start();
                    Invalidate();
                    Update();
                }
                return;
            }

            if (HasAnyBackgroundForwardVisible(nowUtc))
            {
                EnsureDisplayedBackgroundForwardKind(nowUtc);
                _backgroundForwardTimer.Start();
                var activeBg = GetCurrentDisplayedBackgroundForwardSlot(out _, out _);
                bool shouldForceBg = activeBg?.State is { IsActive: true, IsQuotaCapPause: true };
                if (!Visible && (AutoShowOverlay || shouldForceBg))
                {
                    TryShowOverlay();
                }
                if (Visible)
                {
                    EnsureTopMost();
                    _updateTimer.Start();
                    _hideCheckTimer.Start();
                    Invalidate();
                    Update();
                }
                return;
            }

            if (Visible)
            {
                _updateTimer.Stop();
                _hideCheckTimer.Stop();
                Hide();
            }
        }

        private void RestrictionWatchdogTimer_Tick(object? sender, EventArgs e)
        {
            if (IsDisposed || Disposing) return;
            if (_isTransferring || _isCompleted || _isFloodRecovered || _isCaptionNoticeActive) return;

            var now = DateTime.UtcNow;
            SyncRestrictionsFromProvider(now);

            if (PruneExpiredFloodSlots(now, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }

            bool hasFlood = _activeFloods.Count > 0;
            bool hasCapWait = HasActiveQuotaCapWait(now);
            bool hasCapBgForward = HasActiveQuotaCapBackgroundForward(now);

            if (hasFlood || hasCapWait || hasCapBgForward)
            {
                bool needsShow = !Visible && !IsFullScreenAppRunning();
                bool needsSwitchToCap = Visible && !hasFlood && hasCapWait && !_isRateWaitActive;
                if (needsShow || needsSwitchToCap)
                {
                    RestoreNextActiveOverlayAfterForeground(now, syncFromProvider: false);
                }
                return;
            }

            if (Visible && !_isRateWaitActive && !HasAnyBackgroundForwardVisible(now))
            {
                _updateTimer.Stop();
                _hideCheckTimer.Stop();
                Hide();
            }
        }

        public void ShowFloodWait(int waitSeconds, bool isUploadStopped, string? fileName, bool isDownload, FloodWaitScope floodScope = FloodWaitScope.General, int? initialSeconds = null, bool isPremiumWait = false)
        {
            if (_syncContext != null && SynchronizationContext.Current != _syncContext)
            {
                _syncContext.Post(_ => ShowFloodWait(waitSeconds, isUploadStopped, fileName, isDownload, floodScope, initialSeconds, isPremiumWait), null);
                return;
            }

            if (waitSeconds <= 0) return;

            var now = DateTime.UtcNow;
            _suppressedFloodUntilUtc.Remove(floodScope);
            if (PruneExpiredFloodSlots(now, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }

            bool isNonBlockingBackgroundScope = !isUploadStopped && (floodScope == FloodWaitScope.Caption || floodScope == FloodWaitScope.Background);
            bool effectiveDownload = (floodScope == FloodWaitScope.Download || isDownload) && !isUploadStopped && !isNonBlockingBackgroundScope && floodScope != FloodWaitScope.Forward;
            var candidateUntil = now.AddSeconds(waitSeconds);

            int currentDisplayedPriority = -1;
            if (_displayedFloodScope.HasValue && _activeFloods.TryGetValue(_displayedFloodScope.Value, out var displayedSlot) && displayedSlot.WaitUntilUtc > now)
            {
                currentDisplayedPriority = GetFloodPriority(displayedSlot.Scope, displayedSlot.IsUploadStopped);
            }

            int incomingPriority = GetFloodPriority(floodScope, isUploadStopped);
            bool isNewScope = !_activeFloods.TryGetValue(floodScope, out var existingSlot) || existingSlot.WaitUntilUtc <= now;

            string? fallbackMatchingTransferName =
                !isNonBlockingBackgroundScope &&
                (floodScope == FloodWaitScope.Upload || floodScope == FloodWaitScope.Download) &&
                _isTransferring &&
                !_isCompleted &&
                !_isFloodRecovered &&
                ((floodScope == FloodWaitScope.Upload && _direction == TransferDirection.Upload) ||
                 (floodScope == FloodWaitScope.Download && _direction == TransferDirection.Download))
                    ? _currentFileName
                    : string.Empty;

            if (isNewScope || existingSlot == null)
            {
                existingSlot = new ActiveFloodSlot
                {
                    Scope = floodScope,
                    IsUploadStopped = isUploadStopped,
                    IsDownload = effectiveDownload,
                    IsPremiumWait = isPremiumWait,
                    WaitUntilUtc = candidateUntil,
                    ShownAtUtc = now,
                    InitialSeconds = Math.Max(waitSeconds, initialSeconds ?? waitSeconds),
                    FileName = !string.IsNullOrWhiteSpace(fileName)
                        ? fileName
                        : fallbackMatchingTransferName
                };
                _activeFloods[floodScope] = existingSlot;
            }
            else
            {
                bool upgradedToStop = isUploadStopped && !existingSlot.IsUploadStopped;
                bool upgradedFromPremium = !isPremiumWait && existingSlot.IsPremiumWait;
                bool extendsSignificantly = upgradedToStop || upgradedFromPremium || candidateUntil > existingSlot.WaitUntilUtc.AddSeconds(2);
                if (upgradedFromPremium)
                {
                    existingSlot.WaitUntilUtc = candidateUntil;
                    existingSlot.InitialSeconds = Math.Max(waitSeconds, initialSeconds ?? waitSeconds);
                    existingSlot.IsPremiumWait = false;
                }
                else if (!isPremiumWait || existingSlot.IsPremiumWait)
                {
                    if (upgradedToStop || candidateUntil > existingSlot.WaitUntilUtc.AddSeconds(1))
                    {
                        if (candidateUntil > existingSlot.WaitUntilUtc)
                        {
                            existingSlot.WaitUntilUtc = candidateUntil;
                        }
                        existingSlot.InitialSeconds = Math.Max(existingSlot.InitialSeconds, Math.Max(waitSeconds, initialSeconds ?? waitSeconds));
                    }
                    else if (initialSeconds.HasValue && initialSeconds.Value > existingSlot.InitialSeconds)
                    {
                        existingSlot.InitialSeconds = initialSeconds.Value;
                    }
                }

                existingSlot.IsUploadStopped = existingSlot.IsUploadStopped || isUploadStopped;
                existingSlot.IsDownload = effectiveDownload && !existingSlot.IsUploadStopped;
                existingSlot.ShownAtUtc = now;
                if (!string.IsNullOrWhiteSpace(fileName) && (extendsSignificantly || string.IsNullOrWhiteSpace(existingSlot.FileName)))
                {
                    existingSlot.FileName = fileName;
                }
            }

            if (_displayedFloodScope == null || incomingPriority > currentDisplayedPriority || (isNewScope && incomingPriority == currentDisplayedPriority))
            {
                _displayedFloodScope = floodScope;
                _lastFloodRotationUtc = now;
            }

            _floodCountdownTimer.Start();

            // Не перебиваем активный прогресс-бар скачивания/отправки плашкой фоновых очередей (сама запись при этом сохраняется в _activeFloods)
            if (isNonBlockingBackgroundScope && _isTransferring && !_isCompleted && (now - _lastProgressUpdateTime).TotalSeconds < 2.5)
            {
                return;
            }

            _isFloodRecovered = false;
            _isFloodRecoveredIsPremium = false;
            _isCompleted = false;
            _isCaptionNoticeActive = false;
            _captionRateNotice = null;
            _captionNoticeTimer.Stop();
            _lastProgressUpdateTime = now;
            if (isUploadStopped || HasActiveUploadHardStop(now))
            {
                _isTransferring = false;
                _isFinalizing = false;
                _isMetadata = false;
                _bytesPerSecond = 0;
                MarkSpeedStatesForRebase(null);
            }
            else if (!isNonBlockingBackgroundScope)
            {
                _isTransferring = false;
                _isFinalizing = false;
                _isMetadata = false;
                TransferDirection? targetDirection = floodScope switch
                {
                    FloodWaitScope.Upload => TransferDirection.Upload,
                    FloodWaitScope.Download => TransferDirection.Download,
                    _ => null
                };
                MarkSpeedStatesForRebase(targetDirection);
            }

            _completionTimer.Stop();

            // Плашка о FLOOD_WAIT показывается принудительно даже при отключенной галочке AutoShowOverlay
            if (!TryShowOverlay())
            {
                return;
            }

            EnsureTopMost();
            _updateTimer.Start();
            _hideCheckTimer.Start();
            Invalidate();
            Update();
        }

        public void UpdateUploadRatePacing(UploadRateLimitState? state)
        {
            if (_syncContext != null && SynchronizationContext.Current != _syncContext)
            {
                _syncContext.Post(_ => UpdateUploadRatePacing(state), null);
                return;
            }

            var now = DateTime.UtcNow;
            if (state == null || (!state.IsCapWait && (state.DelayMs <= 0 || state.RequestsInLastHour <= state.PreventiveThreshold)))
            {
                if (state == null)
                {
                    _activeCapWaitState = null;
                }
                else if (_activeCapWaitState != null && _activeCapWaitState.IsForward == state.IsForward)
                {
                    _activeCapWaitState = null;
                }

                _uploadRateWarning = null;
                _isRateWaitActive = false;
                _rateWaitUntilUtc = DateTime.MinValue;
                _rateWaitInitialSeconds = 0;

                if (!_isTransferring && !_isCompleted && !_isFloodRecovered && !_isCaptionNoticeActive)
                {
                    RestoreNextActiveOverlayAfterForeground(now, syncFromProvider: false);
                }
                else if (Visible)
                {
                    Invalidate();
                }
                return;
            }

            _uploadRateWarning = state;
            if (state.IsCapWait && state.IsWaitingNow && state.WaitUntilUtc.HasValue && state.WaitUntilUtc.Value > now)
            {
                _activeCapWaitState = state;
            }
            else if (_activeCapWaitState != null && _activeCapWaitState.IsForward == state.IsForward)
            {
                _activeCapWaitState = null;
            }

            if (state.IsWaitingNow && state.WaitUntilUtc.HasValue)
            {
                var stopScope = state.IsForward ? FloodWaitScope.Forward : FloodWaitScope.Upload;
                if (HasActiveHardStopForScope(stopScope, now))
                {
                    return;
                }

                _isRateWaitActive = true;
                _rateWaitUntilUtc = state.WaitUntilUtc.Value;
                _rateWaitInitialSeconds = Math.Max(1, state.InitialWaitSeconds);
                _direction = TransferDirection.Upload;
                if (!string.IsNullOrWhiteSpace(state.FileName))
                {
                    _currentFileName = state.FileName;
                }
                _isTransferring = false;
                _isFinalizing = false;
                _isCompleted = false;
                _isMetadata = false;
                _isFloodRecovered = false;
                _isFloodRecoveredIsPremium = false;
                _isCaptionNoticeActive = false;
                _captionRateNotice = null;
                _captionNoticeTimer.Stop();
                _bytesPerSecond = 0;
                MarkSpeedStatesForRebase(TransferDirection.Upload);
                _lastProgressUpdateTime = now;
                _completionTimer.Stop();

                if (!TryShowOverlay())
                {
                    return;
                }

                EnsureTopMost();
                _updateTimer.Start();
                _hideCheckTimer.Start();
                Invalidate();
                Update();
            }
            else
            {
                _isRateWaitActive = false;
                _rateWaitUntilUtc = DateTime.MinValue;
                Invalidate();
            }
        }

        public void ShowCaptionRateNotice(CaptionRateNoticeState? notice)
        {
            if (_syncContext != null && SynchronizationContext.Current != _syncContext)
            {
                _syncContext.Post(_ => ShowCaptionRateNotice(notice), null);
                return;
            }

            if (notice == null || (!notice.IsCapPaused && notice.DelayMs <= 0))
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (PruneExpiredFloodSlots(now, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }

            // Не перебиваем активную передачу, завершение, паузу отправки, любой FLOOD_WAIT или активное фоновое копирование/перемещение
            if (_isTransferring || _isCompleted || _isFloodRecovered || _isRateWaitActive || _activeFloods.Count > 0 || HasAnyActiveBackgroundForward())
            {
                return;
            }

            _captionRateNotice = notice;
            _isCaptionNoticeActive = true;
            _lastProgressUpdateTime = now;

            if (!TryShowOverlay())
            {
                _isCaptionNoticeActive = false;
                _captionRateNotice = null;
                return;
            }

            EnsureTopMost();
            _captionNoticeTimer.Stop();
            _captionNoticeTimer.Start();
            _updateTimer.Start();
            _hideCheckTimer.Start();
            Invalidate();
            Update();
        }

        private bool PruneExpiredBackgroundForwardSlots(DateTime nowUtc)
        {
            if (_backgroundForwardSlots.Count == 0) return false;

            var expired = _backgroundForwardSlots.Values
                .Where(s => !s.State.IsActive && (!s.State.IsCompleted || nowUtc >= s.CompletedExpiresAtUtc))
                .Select(s => s.Kind)
                .ToList();

            if (expired.Count == 0) return false;

            foreach (var kind in expired)
            {
                _backgroundForwardSlots.Remove(kind);
                if (_displayedBackgroundForwardKind == kind)
                {
                    _displayedBackgroundForwardKind = null;
                }
            }
            return true;
        }

        private List<ActiveBackgroundForwardSlot> GetOrderedBackgroundForwardSlots(DateTime nowUtc)
        {
            return _backgroundForwardSlots.Values
                .Where(s => s.State.IsActive || (s.State.IsCompleted && nowUtc < s.CompletedExpiresAtUtc))
                .OrderBy(s => (int)s.Kind)
                .ToList();
        }

        private void EnsureDisplayedBackgroundForwardKind(DateTime nowUtc)
        {
            var ordered = GetOrderedBackgroundForwardSlots(nowUtc);
            if (ordered.Count == 0)
            {
                _displayedBackgroundForwardKind = null;
                return;
            }

            if (_displayedBackgroundForwardKind == null || !ordered.Any(s => s.Kind == _displayedBackgroundForwardKind.Value))
            {
                _displayedBackgroundForwardKind = ordered[0].Kind;
                _lastBackgroundForwardRotationUtc = nowUtc;
            }
        }

        private ActiveBackgroundForwardSlot? GetCurrentDisplayedBackgroundForwardSlot(out int index, out int totalCount)
        {
            var ordered = GetOrderedBackgroundForwardSlots(DateTime.UtcNow);
            totalCount = ordered.Count;
            if (totalCount == 0)
            {
                index = 0;
                _displayedBackgroundForwardKind = null;
                return null;
            }

            if (_displayedBackgroundForwardKind.HasValue)
            {
                int foundIdx = ordered.FindIndex(s => s.Kind == _displayedBackgroundForwardKind.Value);
                if (foundIdx >= 0)
                {
                    index = foundIdx;
                    return ordered[foundIdx];
                }
            }

            _displayedBackgroundForwardKind = ordered[0].Kind;
            index = 0;
            return ordered[0];
        }

        private bool HasAnyBackgroundForwardVisible(DateTime nowUtc)
        {
            PruneExpiredBackgroundForwardSlots(nowUtc);
            return _backgroundForwardSlots.Count > 0;
        }

        private bool HasAnyActiveBackgroundForward()
        {
            return _backgroundForwardSlots.Values.Any(s => s.State.IsActive);
        }

        private void BackgroundForwardTimer_Tick(object? sender, EventArgs e)
        {
            var now = DateTime.UtcNow;
            PruneExpiredBackgroundForwardSlots(now);

            var ordered = GetOrderedBackgroundForwardSlots(now);
            if (ordered.Count == 0)
            {
                _backgroundForwardTimer.Stop();
                if (!_isTransferring &&
                    !_isCompleted &&
                    !_isFloodRecovered &&
                    !_isRateWaitActive &&
                    !_isCaptionNoticeActive)
                {
                    RestoreNextActiveOverlayAfterForeground(now);
                }
                else
                {
                    Invalidate();
                }
                return;
            }

            EnsureDisplayedBackgroundForwardKind(now);

            if (ordered.Count > 1 && (now - _lastBackgroundForwardRotationUtc).TotalSeconds >= FloodRotationIntervalSeconds)
            {
                int currentIdx = _displayedBackgroundForwardKind.HasValue
                    ? ordered.FindIndex(s => s.Kind == _displayedBackgroundForwardKind.Value)
                    : -1;
                int nextIdx = (currentIdx + 1) % ordered.Count;
                _displayedBackgroundForwardKind = ordered[nextIdx].Kind;
                _lastBackgroundForwardRotationUtc = now;
            }

            if (!Visible &&
                !_isTransferring &&
                !_isCompleted &&
                !_isFloodRecovered &&
                !_isRateWaitActive &&
                !_isCaptionNoticeActive &&
                _activeFloods.Count == 0 &&
                !HasActiveQuotaCapWait(now) &&
                !IsFullScreenAppRunning() &&
                (AutoShowOverlay || ordered.Any(s => s.State.IsActive && s.State.IsQuotaCapPause)))
            {
                TryShowOverlay();
            }

            Invalidate();
        }

        public void UpdateVirtualForwardProgress(VirtualForwardProgressState? state)
        {
            UpdateBackgroundForwardProgress(state?.OperationKind ?? BackgroundForwardOperationKind.VirtualCopy, state);
        }

        public void UpdateChannelMigrationProgress(VirtualForwardProgressState? state)
        {
            UpdateBackgroundForwardProgress(BackgroundForwardOperationKind.ChannelMigration, state);
        }

        private void UpdateBackgroundForwardProgress(BackgroundForwardOperationKind kind, VirtualForwardProgressState? state)
        {
            if (_syncContext != null && SynchronizationContext.Current != _syncContext)
            {
                _syncContext.Post(_ => UpdateBackgroundForwardProgress(kind, state), null);
                return;
            }

            var now = DateTime.UtcNow;
            if (PruneExpiredFloodSlots(now, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }
            PruneExpiredBackgroundForwardSlots(now);

            if (state == null)
            {
                _backgroundForwardSlots.Remove(kind);
                if (_displayedBackgroundForwardKind == kind)
                {
                    _displayedBackgroundForwardKind = null;
                }

                if (_backgroundForwardSlots.Count == 0)
                {
                    _backgroundForwardTimer.Stop();
                    if (!_isTransferring &&
                        !_isCompleted &&
                        !_isFloodRecovered &&
                        !_isRateWaitActive &&
                        !_isCaptionNoticeActive)
                    {
                        RestoreNextActiveOverlayAfterForeground(now);
                    }
                    else
                    {
                        Invalidate();
                    }
                }
                else
                {
                    EnsureDisplayedBackgroundForwardKind(now);
                    Invalidate();
                }
                return;
            }

            if (state.IsActive)
            {
                _backgroundForwardSlots[kind] = new ActiveBackgroundForwardSlot
                {
                    Kind = kind,
                    State = state,
                    CompletedExpiresAtUtc = DateTime.MaxValue
                };

                if (_displayedBackgroundForwardKind == null)
                {
                    _displayedBackgroundForwardKind = kind;
                    _lastBackgroundForwardRotationUtc = now;
                }

                _backgroundForwardTimer.Start();

                if (!Visible && (AutoShowOverlay || state.IsQuotaCapPause) && !IsFullScreenAppRunning())
                {
                    TryShowOverlay();
                }

                if (Visible)
                {
                    EnsureTopMost();
                    _updateTimer.Start();
                    _hideCheckTimer.Start();
                    Invalidate();
                }
                return;
            }

            if (state.IsCompleted)
            {
                _backgroundForwardSlots[kind] = new ActiveBackgroundForwardSlot
                {
                    Kind = kind,
                    State = state,
                    CompletedExpiresAtUtc = now.AddMilliseconds(2200)
                };

                _displayedBackgroundForwardKind = kind;
                _lastBackgroundForwardRotationUtc = now;
                _backgroundForwardTimer.Start();

                if (!Visible && AutoShowOverlay && !IsFullScreenAppRunning())
                {
                    TryShowOverlay();
                }

                if (Visible)
                {
                    EnsureTopMost();
                    _updateTimer.Start();
                    _hideCheckTimer.Start();
                    Invalidate();
                }
            }
        }

        private void FloodCountdownTimer_Tick(object? sender, EventArgs e)
        {
            if (_activeFloods.Count == 0)
            {
                _floodCountdownTimer.Stop();
                return;
            }

            var now = DateTime.UtcNow;
            bool anyExpired = PruneExpiredFloodSlots(now, out FloodWaitScope finishedScope, out bool wasStopped, out bool wasPremium);
            if (anyExpired)
            {
                OnFloodCountdownExpired?.Invoke();

                if (_activeFloods.Count == 0)
                {
                    _floodCountdownTimer.Stop();
                    if (!_isTransferring)
                    {
                        _isFloodRecovered = true;
                        _isFloodRecoveredIsPremium = wasPremium;
                        _isCompleted = true;
                        _isMetadata = false;
                        _isFinalizing = false;
                        _currentFileName = wasStopped
                            ? (finishedScope == FloodWaitScope.Forward ? "Копирование снова доступно ✔" : "Отправка снова доступна ✔")
                            : (wasPremium
                                ? "Пауза FLOOD_PREMIUM_WAIT завершена ✔"
                                : finishedScope switch
                                {
                                    FloodWaitScope.Caption => "Обновление подписей возобновлено ✔",
                                    FloodWaitScope.Background => "Фоновые операции возобновлены ✔",
                                    FloodWaitScope.Forward => "Пересылка снова доступна ✔",
                                    FloodWaitScope.Download => "Скачивание снова доступно ✔",
                                    _ => "Пауза FLOOD_WAIT завершена ✔"
                                });
                        Invalidate();
                        Update();
                        _completionTimer.Stop();
                        _completionTimer.Start();
                    }
                    else
                    {
                        Invalidate();
                        Update();
                    }
                    return;
                }

                // Остались другие активные флуды — сразу переключаемся на следующий без скрытия плашки
                EnsureDisplayedFloodScope(now);
            }

            var ordered = GetOrderedActiveFloods();
            if (ordered.Count > 1 && (now - _lastFloodRotationUtc).TotalSeconds >= FloodRotationIntervalSeconds)
            {
                int currentIdx = _displayedFloodScope.HasValue
                    ? ordered.FindIndex(s => s.Scope == _displayedFloodScope.Value)
                    : -1;
                int nextIdx = (currentIdx + 1) % ordered.Count;
                _displayedFloodScope = ordered[nextIdx].Scope;
                _lastFloodRotationUtc = now;
            }

            if (!_isTransferring && !_isCompleted && !Visible && !IsFullScreenAppRunning())
            {
                TryShowOverlay();
            }

            Invalidate();
        }

        private void MarkSpeedStatesForRebase(TransferDirection? directionFilter)
        {
            foreach (var kvp in _speedStates)
            {
                if (!directionFilter.HasValue || kvp.Key.Direction == directionFilter.Value)
                {
                    kvp.Value.NeedsRebase = true;
                }
            }
        }

        private void PruneExpiredSpeedStates(DateTime nowUtc)
        {
            if (_speedStates.Count == 0) return;

            List<TransferSpeedKey>? expired = null;
            foreach (var kvp in _speedStates)
            {
                if ((nowUtc - kvp.Value.LastSeenUtc).TotalSeconds > SpeedStateRetentionSeconds)
                {
                    expired ??= new List<TransferSpeedKey>();
                    expired.Add(kvp.Key);
                }
            }

            if (expired != null)
            {
                foreach (var key in expired)
                {
                    _speedStates.Remove(key);
                }
            }
        }

        public void UpdateProgress(string fileName, long current, long total, TransferDirection direction = TransferDirection.Upload, int queueCount = 0)
        {
            long callSeq = Interlocked.Increment(ref _transferCallbackSeq);
            DateTime sampleUtc = DateTime.UtcNow;
            UpdateProgressInternal(fileName, current, total, direction, queueCount, callSeq, sampleUtc);
        }

        private void UpdateProgressInternal(string fileName, long current, long total, TransferDirection direction, int queueCount, long callSeq, DateTime sampleUtc)
        {
            if (_syncContext != null && SynchronizationContext.Current != _syncContext)
            {
                _syncContext.Post(_ => UpdateProgressInternal(fileName, current, total, direction, queueCount, callSeq, sampleUtc), null);
                return;
            }

            long terminalSeq = direction == TransferDirection.Download ? _lastDownloadTerminalSeq : _lastUploadTerminalSeq;
            if (callSeq < terminalSeq)
            {
                return;
            }

            // Если для этого файла полная передача уже была завершена на 100%, игнорируем любые остаточные/запоздалые обновления
            // пока активен таймер завершения (_completionTimer.Enabled), чтобы не сбивать финальную плашку.
            // Плашку завершения метаданных (_isMetadata == true) прерываем сразу при поступлении прогресса реального скачивания.
            if (_isCompleted && !_isMetadata && _currentFileName == fileName && _direction == direction)
            {
                if (_completionTimer.Enabled)
                {
                    return;
                }
                _isCompleted = false;
            }

            var now = DateTime.UtcNow;
            if (PruneExpiredFloodSlots(now, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }

            if (_activeFloods.Count > 0)
            {
                bool hardStopActive = direction == TransferDirection.Download
                    ? HasActiveUploadHardStop(now)
                    : HasActiveHardStopForScope(FloodWaitScope.Upload, now);
                if (hardStopActive)
                {
                    _currentBytes = Math.Max(_currentBytes, current);
                    _totalBytes = total;
                    if (_speedStates.TryGetValue(new TransferSpeedKey(direction, fileName ?? string.Empty), out var stoppedSpeedState))
                    {
                        stoppedSpeedState.NeedsRebase = true;
                        stoppedSpeedState.LastSeenUtc = now;
                    }
                    return;
                }

                if (direction == TransferDirection.Download &&
                    _activeFloods.TryGetValue(FloodWaitScope.Download, out var dlSlot))
                {
                    if ((now - dlSlot.ShownAtUtc).TotalSeconds < FloodResumeGraceSeconds)
                    {
                        _currentBytes = Math.Max(_currentBytes, current);
                        _totalBytes = total;
                        if (_speedStates.TryGetValue(new TransferSpeedKey(direction, fileName ?? string.Empty), out var dlSpeedState))
                        {
                            dlSpeedState.NeedsRebase = true;
                            dlSpeedState.LastSeenUtc = now;
                        }
                        return;
                    }
                    _suppressedFloodUntilUtc[FloodWaitScope.Download] = dlSlot.WaitUntilUtc;
                    _activeFloods.Remove(FloodWaitScope.Download);
                    if (_displayedFloodScope == FloodWaitScope.Download) _displayedFloodScope = null;
                }

                if (direction == TransferDirection.Upload &&
                    _activeFloods.TryGetValue(FloodWaitScope.Upload, out var ulSlot) &&
                    !ulSlot.IsUploadStopped)
                {
                    if ((now - ulSlot.ShownAtUtc).TotalSeconds < FloodResumeGraceSeconds)
                    {
                        _currentBytes = Math.Max(_currentBytes, current);
                        _totalBytes = total;
                        if (_speedStates.TryGetValue(new TransferSpeedKey(direction, fileName ?? string.Empty), out var ulSpeedState))
                        {
                            ulSpeedState.NeedsRebase = true;
                            ulSpeedState.LastSeenUtc = now;
                        }
                        return;
                    }
                    _suppressedFloodUntilUtc[FloodWaitScope.Upload] = ulSlot.WaitUntilUtc;
                    _activeFloods.Remove(FloodWaitScope.Upload);
                    if (_displayedFloodScope == FloodWaitScope.Upload) _displayedFloodScope = null;
                }

                if (_activeFloods.TryGetValue(FloodWaitScope.General, out var genSlot))
                {
                    _suppressedFloodUntilUtc[FloodWaitScope.General] = genSlot.WaitUntilUtc;
                    _activeFloods.Remove(FloodWaitScope.General);
                    if (_displayedFloodScope == FloodWaitScope.General) _displayedFloodScope = null;
                }

                if (_activeFloods.Count == 0)
                {
                    _floodCountdownTimer.Stop();
                    if (!AutoShowOverlay && Visible && !_isFloodRecovered)
                    {
                        _isTransferring = false;
                        _isFinalizing = false;
                        if (HasActiveQuotaCapWait(now) || HasAnyBackgroundForwardVisible(now))
                        {
                            RestoreNextActiveOverlayAfterForeground(now, syncFromProvider: false);
                        }
                        else
                        {
                            _updateTimer.Stop();
                            _hideCheckTimer.Stop();
                            Hide();
                        }
                        return;
                    }
                }
            }
            _isFloodRecovered = false;
            _isFloodRecoveredIsPremium = false;
            _isRateWaitActive = false;
            _rateWaitUntilUtc = DateTime.MinValue;
            _isCaptionNoticeActive = false;
            _captionRateNotice = null;
            _captionNoticeTimer.Stop();

            _queueCount = queueCount;

            // Отменяем любой таймер закрытия от предыдущих файлов
            if (_completionTimer.Enabled)
            {
                AppLogger.Info("TrayProgressOverlay", $"Остановлен активный _completionTimer для файла {fileName}");
                _completionTimer.Stop();
            }

            string normalizedFileName = fileName ?? string.Empty;
            bool fileChanged = !string.Equals(_currentFileName, normalizedFileName, StringComparison.Ordinal);
            bool contextChanged = fileChanged || _direction != direction || _isMetadata;

            _direction = direction;
            _isMetadata = false;

            if (contextChanged)
            {
                _currentFileName = normalizedFileName;
                if (fileChanged)
                {
                    _marqueeLastFileName = normalizedFileName;
                    _marqueeStartTime = now;
                }
                _isCompleted = false;
            }

            PruneExpiredSpeedStates(now);
            var speedKey = new TransferSpeedKey(direction, normalizedFileName);
            if (!_speedStates.TryGetValue(speedKey, out var speedState))
            {
                speedState = new TransferSpeedState
                {
                    LastCalcTimeUtc = sampleUtc,
                    LastBytes = current,
                    MaxBytes = current,
                    BytesPerSecond = 0,
                    LastSeenUtc = now,
                    HasSpeedSample = false,
                    NeedsRebase = false
                };
                _speedStates[speedKey] = speedState;
                _currentBytes = current;
            }
            else
            {
                // Если произошел резкий откат назад (перемотка видео в плеере назад или старт заново)
                if (current < speedState.MaxBytes - 2097152L || (current < speedState.MaxBytes && speedState.MaxBytes >= total))
                {
                    speedState.LastCalcTimeUtc = sampleUtc;
                    speedState.LastBytes = current;
                    speedState.MaxBytes = current;
                    speedState.BytesPerSecond = 0;
                    speedState.HasSpeedSample = false;
                    speedState.NeedsRebase = false;
                    _currentBytes = current;
                }
                else
                {
                    long effectiveBytes = Math.Max(speedState.MaxBytes, current);
                    speedState.MaxBytes = effectiveBytes;
                    _currentBytes = effectiveBytes;
                }
                speedState.LastSeenUtc = now;
            }

            _totalBytes = total;
            _isTransferring = true;
            _isCompleted = false;
            _lastProgressUpdateTime = now;

            long metadataLimit = 1572864;
            if (_direction == TransferDirection.Upload && total > metadataLimit && current >= total)
            {
                _isFinalizing = true;
                _bytesPerSecond = 0;
            }
            else if (_direction == TransferDirection.Download && total > 0 && current >= total)
            {
                _isFinalizing = false;
                _bytesPerSecond = 0;
            }
            else
            {
                _isFinalizing = false;
                var elapsed = (sampleUtc - speedState.LastCalcTimeUtc).TotalSeconds;
                if (speedState.NeedsRebase || elapsed > StaleSpeedGapSeconds)
                {
                    speedState.LastBytes = _currentBytes;
                    speedState.LastCalcTimeUtc = sampleUtc;
                    speedState.NeedsRebase = false;
                }
                else
                {
                    double minWindow = speedState.HasSpeedSample ? RegularSpeedSampleMinSeconds : InitialSpeedSampleMinSeconds;
                    if (elapsed >= minWindow)
                    {
                        long bytesDiff = _currentBytes - speedState.LastBytes;
                        if (bytesDiff >= 0)
                        {
                            double instantSpeed = bytesDiff / elapsed;
                            speedState.BytesPerSecond = speedState.BytesPerSecond <= 0
                                ? instantSpeed
                                : (speedState.BytesPerSecond * 0.7 + instantSpeed * 0.3);
                            speedState.HasSpeedSample = true;
                        }
                        speedState.LastBytes = _currentBytes;
                        speedState.LastCalcTimeUtc = sampleUtc;
                    }
                }
                _bytesPerSecond = speedState.BytesPerSecond;
            }

            // Если окно скрыто — позиционируем и показываем (принудительно при активном замедлении отправки или если включено AutoShowOverlay)
            bool hasUploadRateWarning = direction == TransferDirection.Upload && _uploadRateWarning != null && _uploadRateWarning.DelayMs > 0;
            if (!Visible)
            {
                if ((!AutoShowOverlay && !hasUploadRateWarning) || !TryShowOverlay())
                {
                    _hideCheckTimer.Start();
                    return;
                }
                AppLogger.Info("TrayProgressOverlay", $"Показ окна прогресса [{_direction}] для {fileName} ({current}/{total})");
            }

            Invalidate();
            Update(); // Принудительно запускаем перерисовку очереди WM_PAINT
        }

        private void PruneExpiredMetadataCompletedFiles(DateTime now)
        {
            if (_completedMetadataFiles.Count == 0) return;

            List<string>? expired = null;
            foreach (var kvp in _completedMetadataFiles)
            {
                if ((now - kvp.Value).TotalMinutes > MetadataCompletedRetentionMinutes)
                {
                    expired ??= new List<string>();
                    expired.Add(kvp.Key);
                }
            }
            if (expired != null)
            {
                foreach (var key in expired)
                {
                    _completedMetadataFiles.Remove(key);
                }
            }

            if (_completedMetadataFiles.Count > MaxMetadataCompletedEntries)
            {
                var oldest = _completedMetadataFiles
                    .OrderBy(kvp => kvp.Value)
                    .Take(_completedMetadataFiles.Count - MaxMetadataCompletedEntries)
                    .Select(kvp => kvp.Key)
                    .ToList();
                foreach (var key in oldest)
                {
                    _completedMetadataFiles.Remove(key);
                }
            }
        }

        public void UpdateMetadataProgress(string fileName, long current, long total)
        {
            if (_syncContext != null && SynchronizationContext.Current != _syncContext)
            {
                _syncContext.Post(_ => UpdateMetadataProgress(fileName, current, total), null);
                return;
            }

            var now = DateTime.UtcNow;
            PruneExpiredMetadataCompletedFiles(now);
            if (PruneExpiredFloodSlots(now, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }

            if (HasActiveUploadHardStop(now))
            {
                return;
            }

            // Если окно скрыто, UpdateMetadataProgress его всё равно не показывает — не взводим впустую _isTransferring и таймер неактивности
            if (!Visible)
            {
                return;
            }

            // Не перебиваем активную передачу или ещё видимую финальную плашку завершения (_completionTimer)
            if ((_isTransferring && !_isMetadata) || (_isCompleted && _completionTimer.Enabled))
            {
                return;
            }

            // Если для этого файла передача уже завершилась на 100%, игнорируем любые обновления
            if (_isCompleted && _currentFileName == fileName)
            {
                return;
            }

            // Если для этого файла уже были показаны метаданные (CompleteMetadata) — не показываем прогресс повторно
            if (!string.IsNullOrEmpty(fileName) && _completedMetadataFiles.ContainsKey(fileName))
            {
                return;
            }

            if (_completionTimer.Enabled)
            {
                _completionTimer.Stop();
            }

            if (_currentFileName != fileName)
            {
                _currentFileName = fileName;
                _isCompleted = false;
            }

            _direction = TransferDirection.Download;
            _isMetadata = true;
            _isFloodRecovered = false;
            _isFloodRecoveredIsPremium = false;
            _isRateWaitActive = false;
            _rateWaitUntilUtc = DateTime.MinValue;
            _isCaptionNoticeActive = false;
            _captionRateNotice = null;
            _captionNoticeTimer.Stop();
            _currentBytes = current;
            _totalBytes = total;
            _isTransferring = true;
            _isCompleted = false;
            _isFinalizing = false;
            _lastProgressUpdateTime = now;
            _hideCheckTimer.Start();

            Invalidate();
            Update();
        }

        public void UpdateChunkProgress(string fileName, long current, long total) => UpdateMetadataProgress(fileName, current, total);

        public void CompleteMetadata(string fileName)
        {
            if (_syncContext != null && SynchronizationContext.Current != _syncContext)
            {
                _syncContext.Post(_ => CompleteMetadata(fileName), null);
                return;
            }

            var now = DateTime.UtcNow;
            PruneExpiredMetadataCompletedFiles(now);
            if (PruneExpiredFloodSlots(now, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }

            if (HasActiveUploadHardStop(now))
            {
                return;
            }

            // Защита от повторного показа плашки для одного и того же файла (не сбрасывается другими файлами)
            if (!string.IsNullOrEmpty(fileName))
            {
                if (_completedMetadataFiles.ContainsKey(fileName))
                {
                    return;
                }
                _completedMetadataFiles[fileName] = now;
            }

            AppLogger.Info("TrayProgressOverlay", $"CompleteMetadata вызван для '{fileName}'. Показ оверлея 'МЕТАДАННЫЕ ПОЛУЧЕНЫ'...");
            _direction = TransferDirection.Download;
            _isTransferring = false;
            _isFinalizing = false;
            _isMetadata = true;
            _isFloodRecovered = false;
            _isFloodRecoveredIsPremium = false;
            _isRateWaitActive = false;
            _rateWaitUntilUtc = DateTime.MinValue;
            _isCompleted = true;
            _isCaptionNoticeActive = false;
            _captionRateNotice = null;
            _captionNoticeTimer.Stop();
            _currentFileName = fileName;
            _bytesPerSecond = 0;

            if (!Visible)
            {
                if (!AutoShowOverlay || !TryShowOverlay())
                {
                    _isCompleted = false;
                    _currentFileName = string.Empty;
                    RestoreNextActiveOverlayAfterForeground(now);
                    return;
                }
            }

            Invalidate();
            Update();

            _completionTimer.Stop();
            _completionTimer.Start();
        }

        public void CompleteTransfer(string fileName, TransferDirection direction = TransferDirection.Upload)
        {
            long callSeq = Interlocked.Increment(ref _transferCallbackSeq);
            CompleteTransferInternal(fileName, direction, callSeq);
        }

        private void CompleteTransferInternal(string fileName, TransferDirection direction, long callSeq)
        {
            if (_syncContext != null && SynchronizationContext.Current != _syncContext)
            {
                _syncContext.Post(_ => CompleteTransferInternal(fileName, direction, callSeq), null);
                return;
            }

            if (direction == TransferDirection.Download)
            {
                if (callSeq > _lastDownloadTerminalSeq) _lastDownloadTerminalSeq = callSeq;
            }
            else
            {
                if (callSeq > _lastUploadTerminalSeq) _lastUploadTerminalSeq = callSeq;
            }

            var now = DateTime.UtcNow;
            if (PruneExpiredFloodSlots(now, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }

            if (_activeFloods.Count > 0)
            {
                if (HasActiveUploadHardStop(now) && direction == TransferDirection.Download)
                {
                    return;
                }

                if (direction == TransferDirection.Download)
                {
                    if (_activeFloods.TryGetValue(FloodWaitScope.Download, out var dlSlot))
                    {
                        _suppressedFloodUntilUtc[FloodWaitScope.Download] = dlSlot.WaitUntilUtc;
                        _activeFloods.Remove(FloodWaitScope.Download);
                        if (_displayedFloodScope == FloodWaitScope.Download) _displayedFloodScope = null;
                    }
                }
                else if (_activeFloods.TryGetValue(FloodWaitScope.Upload, out var ulSlot) && !ulSlot.IsUploadStopped)
                {
                    _suppressedFloodUntilUtc[FloodWaitScope.Upload] = ulSlot.WaitUntilUtc;
                    _activeFloods.Remove(FloodWaitScope.Upload);
                    if (_displayedFloodScope == FloodWaitScope.Upload) _displayedFloodScope = null;
                }

                if (_activeFloods.TryGetValue(FloodWaitScope.General, out var genSlot))
                {
                    _suppressedFloodUntilUtc[FloodWaitScope.General] = genSlot.WaitUntilUtc;
                    _activeFloods.Remove(FloodWaitScope.General);
                    if (_displayedFloodScope == FloodWaitScope.General) _displayedFloodScope = null;
                }

                if (_activeFloods.Count == 0)
                {
                    _floodCountdownTimer.Stop();
                }
            }
            _isFloodRecovered = false;
            _isFloodRecoveredIsPremium = false;
            _isRateWaitActive = false;
            _rateWaitUntilUtc = DateTime.MinValue;
            _isCaptionNoticeActive = false;
            _captionRateNotice = null;
            _captionNoticeTimer.Stop();

            AppLogger.Info("TrayProgressOverlay", $"CompleteTransfer [{direction}] вызван для '{fileName}'. Запуск _completionTimer...");
            _currentFileName = fileName;
            _direction = direction;
            _isTransferring = false;
            _isFinalizing = false;
            _isMetadata = false; // При полном скачивании файла сбрасываем флаг метаданных
            _isCompleted = true;
            if (_totalBytes > 0)
            {
                _currentBytes = _totalBytes;
            }
            _bytesPerSecond = 0;
            if (!string.IsNullOrEmpty(fileName))
            {
                _speedStates.Remove(new TransferSpeedKey(direction, fileName));
            }

            bool hasUploadRateWarning = direction == TransferDirection.Upload && _uploadRateWarning != null && _uploadRateWarning.DelayMs > 0;
            if (!Visible)
            {
                if ((!AutoShowOverlay && !hasUploadRateWarning) || !TryShowOverlay())
                {
                    _isCompleted = false;
                    _currentFileName = string.Empty;
                    RestoreNextActiveOverlayAfterForeground(now);
                    return;
                }
            }

            Invalidate();
            Update();

            _completionTimer.Stop();
            _completionTimer.Interval = hasUploadRateWarning ? 2200 : 1400;
            _completionTimer.Start();
        }

        // Для обратной совместимости
        public void CompleteUpload(string fileName) => CompleteTransfer(fileName, TransferDirection.Upload);

        public void CancelTransfer(string fileName, TransferDirection direction = TransferDirection.Upload)
        {
            long callSeq = Interlocked.Increment(ref _transferCallbackSeq);
            CancelTransferInternal(fileName, direction, callSeq);
        }

        private void CancelTransferInternal(string fileName, TransferDirection direction, long callSeq)
        {
            if (_syncContext != null && SynchronizationContext.Current != _syncContext)
            {
                _syncContext.Post(_ => CancelTransferInternal(fileName, direction, callSeq), null);
                return;
            }

            if ((_isTransferring || _isCompleted) && _direction != direction)
            {
                if (direction == TransferDirection.Download)
                {
                    if (callSeq > _lastDownloadTerminalSeq) _lastDownloadTerminalSeq = callSeq;
                }
                else
                {
                    if (callSeq > _lastUploadTerminalSeq) _lastUploadTerminalSeq = callSeq;
                }
                return;
            }

            if (_isTransferring &&
                _direction == direction &&
                !string.IsNullOrEmpty(_currentFileName) &&
                !string.IsNullOrEmpty(fileName) &&
                !string.Equals(_currentFileName, fileName, StringComparison.Ordinal))
            {
                return;
            }

            if (direction == TransferDirection.Download)
            {
                if (callSeq > _lastDownloadTerminalSeq) _lastDownloadTerminalSeq = callSeq;
            }
            else
            {
                if (callSeq > _lastUploadTerminalSeq) _lastUploadTerminalSeq = callSeq;
            }

            var now = DateTime.UtcNow;
            if (PruneExpiredFloodSlots(now, out _, out _, out _))
            {
                OnFloodCountdownExpired?.Invoke();
            }

            if (HasActiveUploadHardStop(now))
            {
                // При жёсткой остановке из-за FLOOD_WAIT > 60 не скрываем информационную плашку при откатах отменённых узлов
                _isTransferring = false;
                _isFinalizing = false;
                RestoreNextActiveOverlayAfterForeground(now);
                return;
            }

            AppLogger.Info("TrayProgressOverlay", $"CancelTransfer [{direction}] вызван для '{fileName}'. Сброс состояния и скрытие оверлея.");
            _isTransferring = false;
            _isCompleted = false;
            _isFinalizing = false;
            _isMetadata = false;
            _isFloodRecovered = false;
            _isFloodRecoveredIsPremium = false;
            _isRateWaitActive = false;
            _rateWaitUntilUtc = DateTime.MinValue;
            _isCaptionNoticeActive = false;
            _captionRateNotice = null;
            _captionNoticeTimer.Stop();
            _currentFileName = string.Empty;
            _currentBytes = 0;
            _totalBytes = 0;
            _bytesPerSecond = 0;
            if (!string.IsNullOrEmpty(fileName))
            {
                _speedStates.Remove(new TransferSpeedKey(direction, fileName));
            }

            _completionTimer.Stop();
            RestoreNextActiveOverlayAfterForeground(now);
        }

        private float GetDpiScale()
        {
            int dpi = DeviceDpi;
            if (dpi <= 0 && IsHandleCreated)
            {
                using var g = CreateGraphics();
                dpi = (int)Math.Round(g.DpiX);
            }
            return dpi > 0 ? dpi / 96f : 1.0f;
        }

        private static int ScalePx(int basePx, float dpiScale) => Math.Max(1, (int)Math.Round(basePx * dpiScale));

        private static float ScalePxF(float basePx, float dpiScale) => basePx * dpiScale;

        private void ApplyDpiScale(float dpiScale)
        {
            if (dpiScale <= 0f) dpiScale = 1.0f;
            _currentDpiScale = dpiScale;

            int targetWidth = ScalePx(BaseWidth, dpiScale);
            int targetHeight = ScalePx(BaseHeight, dpiScale);
            if (Size.Width != targetWidth || Size.Height != targetHeight)
            {
                Size = new Size(targetWidth, targetHeight);
            }
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            float scale = e.DeviceDpiNew > 0 ? e.DeviceDpiNew / 96f : GetDpiScale();
            ApplyDpiScale(scale);
            if (Visible)
            {
                PositionNearTray();
                EnsureTopMost();
                Invalidate();
            }
        }

        private void PositionNearTray()
        {
            // Автоматическое позиционирование в правом нижнем углу над панелью задач.
            // Сначала масштабируем размер под актуальный DPI, затем вычисляем координаты.
            float dpiScale = GetDpiScale();
            ApplyDpiScale(dpiScale);

            var workingArea = Screen.PrimaryScreen?.WorkingArea ?? Screen.GetWorkingArea(Point.Empty);
            int margin = ScalePx(BaseScreenMargin, dpiScale);
            int x = workingArea.Right - Width - margin;
            int y = workingArea.Bottom - Height - margin;

            Location = new Point(x, y);

            // Если перенос в область рабочего стола вызвал смену монитора/DPI — синхронизируем размер и позицию повторно
            float postMoveScale = GetDpiScale();
            if (Math.Abs(postMoveScale - dpiScale) > 0.01f)
            {
                ApplyDpiScale(postMoveScale);
                margin = ScalePx(BaseScreenMargin, postMoveScale);
                Location = new Point(workingArea.Right - Width - margin, workingArea.Bottom - Height - margin);
            }
        }

        private void HideCheckTimer_Tick(object? sender, EventArgs e)
        {
            var now = DateTime.UtcNow;

            // Защита от зависания окна при обрыве потока (включая скрытый режим при AutoShowOverlay=false или полноэкранном режиме):
            // при передаче данных таймаут 4 сек, при финализации в Telegram - до 12 сек.
            var secondsSinceProgress = (now - _lastProgressUpdateTime).TotalSeconds;
            double maxAllowedInactivity = _isFinalizing ? 12.0 : 4.0;
            if ((_isTransferring || _isFinalizing) && secondsSinceProgress >= maxAllowedInactivity)
            {
                if (!_completionTimer.Enabled)
                {
                    AppLogger.Info("TrayProgressOverlay", $"Таймаут неактивности передачи ({secondsSinceProgress:F1} сек). Сброс состояния оверлея.");
                    _isTransferring = false;
                    _isFinalizing = false;
                    _isMetadata = false;
                    if (!string.IsNullOrEmpty(_currentFileName))
                    {
                        _speedStates.Remove(new TransferSpeedKey(_direction, _currentFileName));
                    }
                    PruneExpiredSpeedStates(now);
                    RestoreNextActiveOverlayAfterForeground(now);
                    return;
                }
            }

            if (!Visible)
            {
                if (!_isTransferring && !_isFinalizing)
                {
                    _hideCheckTimer.Stop();
                }
                return;
            }

            // Если прямо во время передачи пользователь включил полноэкранный режим (фильм) - скрываем оверлей
            if (IsFullScreenAppRunning())
            {
                Hide();
                return;
            }

            if (_activeFloods.Count > 0 && !_isTransferring && !_isCompleted && !_isFloodRecovered)
            {
                return;
            }

            if (_isRateWaitActive && !_isTransferring && !_isCompleted && !_isFloodRecovered)
            {
                if (now <= _rateWaitUntilUtc.AddSeconds(10))
                {
                    return;
                }
                _isRateWaitActive = false;
                RestoreNextActiveOverlayAfterForeground(now);
                return;
            }

            if (_isCaptionNoticeActive && !_isTransferring && !_isCompleted && !_isFloodRecovered)
            {
                return;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            float dpiScale = g.DpiY > 0 ? g.DpiY / 96f : _currentDpiScale;
            if (dpiScale <= 0f) dpiScale = 1.0f;

            float padX = ScalePxF(BasePaddingX, dpiScale);
            float availableWidth = Math.Max(10f, Width - padX * 2f);

            int floodSlotIndex = 0;
            int floodTotalCount = 0;
            bool isForegroundTransferActive = _isTransferring || _isCompleted || _isFloodRecovered;
            var activeFloodSlot = !isForegroundTransferActive
                ? GetCurrentDisplayedFloodSlot(out floodSlotIndex, out floodTotalCount)
                : null;
            bool isFloodBannerVisible = activeFloodSlot != null;
            bool isRateWaitVisible = !isFloodBannerVisible &&
                                     _isRateWaitActive &&
                                     _uploadRateWarning != null &&
                                     !isForegroundTransferActive;
            bool isCaptionNoticeVisible = !isFloodBannerVisible &&
                                          !isRateWaitVisible &&
                                          _isCaptionNoticeActive &&
                                          _captionRateNotice != null &&
                                          !isForegroundTransferActive;
            int bgSlotIndex = 0;
            int bgTotalCount = 0;
            bool suppressBackgroundForward = isForegroundTransferActive || isFloodBannerVisible || isRateWaitVisible || isCaptionNoticeVisible;
            var activeBgForwardSlot = !suppressBackgroundForward
                ? GetCurrentDisplayedBackgroundForwardSlot(out bgSlotIndex, out bgTotalCount)
                : null;
            var activeBgForwardState = activeBgForwardSlot?.State;
            bool isVirtualForwardVisible = activeBgForwardState != null;
            bool isChannelMigrationBanner = activeBgForwardState?.OperationKind == BackgroundForwardOperationKind.ChannelMigration;
            bool isUploadRateWarningActive = !isFloodBannerVisible &&
                                             !isCaptionNoticeVisible &&
                                             !isVirtualForwardVisible &&
                                             !_isFloodRecovered &&
                                             _direction == TransferDirection.Upload &&
                                             _uploadRateWarning != null &&
                                             !_uploadRateWarning.IsForward &&
                                             _uploadRateWarning.DelayMs > 0;

            // 1. Скругленный контур и фон
            int cornerRadius = ScalePx(BaseCornerRadius, dpiScale);
            float borderWidth = Math.Max(1f, dpiScale);
            Color borderColor = Color.FromArgb(71, 85, 105); // Slate 600
            if (isFloodBannerVisible && activeFloodSlot != null)
            {
                borderColor = activeFloodSlot.IsUploadStopped
                    ? Color.FromArgb(239, 68, 68)  // Red 500
                    : Color.FromArgb(245, 158, 11); // Amber 500
            }
            else if (isRateWaitVisible || isCaptionNoticeVisible || isUploadRateWarningActive || (isVirtualForwardVisible && activeBgForwardState is { IsCompleted: false } && (activeBgForwardState.DelayMs > 0 || activeBgForwardState.IsQuotaCapPause)))
            {
                borderColor = Color.FromArgb(245, 158, 11); // Amber 500
            }
            else if (_isFloodRecovered || (isVirtualForwardVisible && activeBgForwardState is { IsCompleted: true }))
            {
                borderColor = Color.FromArgb(34, 197, 94); // Green 500
            }

            using (var path = GetRoundedRect(new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1)), cornerRadius))
            {
                using (var brush = new SolidBrush(Color.FromArgb(30, 41, 59))) // Slate 800
                {
                    g.FillPath(brush, path);
                }
                using (var pen = new Pen(borderColor, borderWidth))
                {
                    g.DrawPath(pen, path);
                }
            }

            using var ellipsisFormat = new StringFormat(StringFormat.GenericTypographic)
            {
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            // 2. Заголовок
            Color headerColor = Color.FromArgb(148, 163, 184); // Slate 400
            if (isFloodBannerVisible && activeFloodSlot != null)
            {
                headerColor = activeFloodSlot.IsUploadStopped
                    ? Color.FromArgb(252, 165, 165) // Red 300
                    : Color.FromArgb(252, 211, 77); // Amber 300
            }
            else if (isRateWaitVisible || isCaptionNoticeVisible || isUploadRateWarningActive || (isVirtualForwardVisible && activeBgForwardState is { IsCompleted: false } && (activeBgForwardState.DelayMs > 0 || activeBgForwardState.IsQuotaCapPause)))
            {
                headerColor = Color.FromArgb(252, 211, 77); // Amber 300
            }
            else if (_isFloodRecovered || (isVirtualForwardVisible && activeBgForwardState is { IsCompleted: true }))
            {
                headerColor = Color.FromArgb(74, 222, 128); // Green 400
            }

            using (var titleFont = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(headerColor))
            {
                string header;
                if (isFloodBannerVisible && activeFloodSlot != null)
                {
                    string floodCode = activeFloodSlot.IsPremiumWait ? "FLOOD_PREMIUM_WAIT" : "FLOOD_WAIT";
                    if (activeFloodSlot.IsUploadStopped)
                    {
                        header = activeFloodSlot.Scope == FloodWaitScope.Forward
                            ? $"КОПИРОВАНИЕ ОСТАНОВЛЕНО • {floodCode}"
                            : $"ОТПРАВКА ОСТАНОВЛЕНА • {floodCode}";
                    }
                    else
                    {
                        header = activeFloodSlot.Scope switch
                        {
                            FloodWaitScope.Caption => $"ПАУЗА ПОДПИСЕЙ • {floodCode}",
                            FloodWaitScope.Background => $"ПАУЗА ФОНОВЫХ ОПЕРАЦИЙ • {floodCode}",
                            FloodWaitScope.Forward => $"ПАУЗА ПЕРЕСЫЛКИ • {floodCode}",
                            FloodWaitScope.Download => $"ПАУЗА СКАЧИВАНИЯ • {floodCode}",
                            FloodWaitScope.Upload => $"ПАУЗА ОТПРАВКИ • {floodCode}",
                            _ => activeFloodSlot.IsDownload ? $"ПАУЗА СКАЧИВАНИЯ • {floodCode}" : $"ПАУЗА ПЕРЕДАЧИ • {floodCode}"
                        };
                    }

                    if (floodTotalCount > 1)
                    {
                        header = $"{header} ({floodSlotIndex + 1}/{floodTotalCount})";
                    }
                }
                else if (isRateWaitVisible && _uploadRateWarning != null)
                {
                    string rateActionTitle = _uploadRateWarning.IsForward ? "КОПИРОВАНИЕ" : "ОТПРАВКА";
                    string reqStr = _uploadRateWarning.RequestsInLastHour.ToString("N0", RuNumberCulture);
                    string limStr = _uploadRateWarning.HourlyLimit.ToString("N0", RuNumberCulture);
                    if (_uploadRateWarning.IsCapWait)
                    {
                        header = _queueCount > 1
                            ? $"{rateActionTitle} • ПОТОЛОК КВОТЫ ({reqStr}/{limStr} • в очереди: {_queueCount})"
                            : $"{rateActionTitle} • ПОТОЛОК КВОТЫ ({reqStr}/{limStr})";
                    }
                    else
                    {
                        header = _queueCount > 1
                            ? $"{rateActionTitle} • ЗАМЕДЛЕНИЕ ({reqStr}/{limStr} • в очереди: {_queueCount})"
                            : $"{rateActionTitle} • ЗАМЕДЛЕНИЕ ({reqStr}/{limStr})";
                    }
                }
                else if (isCaptionNoticeVisible && _captionRateNotice != null)
                {
                    string reqStr = _captionRateNotice.RequestsInLastHour.ToString("N0", RuNumberCulture);
                    string limStr = _captionRateNotice.HourlyLimit.ToString("N0", RuNumberCulture);
                    header = _captionRateNotice.IsCapPaused
                        ? $"ПОДПИСИ • РЕЗЕРВ КВОТЫ ({reqStr}/{limStr})"
                        : $"ПОДПИСИ • ЗАМЕДЛЕНИЕ ({reqStr}/{limStr})";
                }
                else if (isVirtualForwardVisible && activeBgForwardState != null)
                {
                    string opTitle = isChannelMigrationBanner ? "ФОНОВОЕ ПЕРЕМЕЩЕНИЕ" : "ФОНОВОЕ КОПИРОВАНИЕ";
                    if (activeBgForwardState.IsCompleted)
                    {
                        header = $"{opTitle} ЗАВЕРШЕНО";
                    }
                    else if (activeBgForwardState.IsQuotaCapPause)
                    {
                        string reqStr = activeBgForwardState.HourlyRequestsCount.ToString("N0", RuNumberCulture);
                        string limStr = activeBgForwardState.HourlyLimit.ToString("N0", RuNumberCulture);
                        header = $"{opTitle} • ПОТОЛОК КВОТЫ ({reqStr}/{limStr})";
                    }
                    else if (activeBgForwardState.DelayMs > 0)
                    {
                        header = $"{opTitle} • ЗАМЕДЛЕНИЕ ({activeBgForwardState.HourlyRequestsCount}/{activeBgForwardState.HourlyLimit})";
                    }
                    else
                    {
                        header = $"{opTitle} В TELEGRAM";
                    }

                    if (bgTotalCount > 1)
                    {
                        header = $"{header} ({bgSlotIndex + 1}/{bgTotalCount})";
                    }
                }
                else if (_isFloodRecovered)
                {
                    header = "ОГРАНИЧЕНИЕ TELEGRAM СНЯТО";
                }
                else if (_isCompleted)
                {
                    if (_isMetadata)
                    {
                        header = "МЕТАДАННЫЕ ПОЛУЧЕНЫ";
                    }
                    else if (isUploadRateWarningActive && _uploadRateWarning != null)
                    {
                        header = _queueCount > 1
                            ? $"ОТПРАВКА • ЗАМЕДЛЕНИЕ ({_uploadRateWarning.RequestsInLastHour}/{_uploadRateWarning.HourlyLimit} • в очереди: {_queueCount})"
                            : $"ОТПРАВКА • ЗАМЕДЛЕНИЕ ({_uploadRateWarning.RequestsInLastHour}/{_uploadRateWarning.HourlyLimit})";
                    }
                    else
                    {
                        header = _direction == TransferDirection.Download ? "СКАЧИВАНИЕ ЗАВЕРШЕНО" : "ОТПРАВКА ЗАВЕРШЕНА";
                    }
                }
                else if (_queueCount > 1)
                {
                    header = _direction == TransferDirection.Download 
                        ? $"СКАЧИВАНИЕ ИЗ TELEGRAM (в очереди: {_queueCount})" 
                        : (isUploadRateWarningActive && _uploadRateWarning != null
                            ? $"ОТПРАВКА • ЗАМЕДЛЕНИЕ ({_uploadRateWarning.RequestsInLastHour}/{_uploadRateWarning.HourlyLimit} • в очереди: {_queueCount})"
                            : $"ОТПРАВКА В TELEGRAM (в очереди: {_queueCount})");
                }
                else if (_isMetadata)
                {
                    header = "МЕТАДАННЫЕ ПОЛУЧЕНЫ";
                }
                else if (_isFinalizing)
                {
                    header = isUploadRateWarningActive && _uploadRateWarning != null
                        ? (_queueCount > 1
                            ? $"ОТПРАВКА • ЗАМЕДЛЕНИЕ ({_uploadRateWarning.RequestsInLastHour}/{_uploadRateWarning.HourlyLimit} • в очереди: {_queueCount})"
                            : $"ОТПРАВКА • ЗАМЕДЛЕНИЕ ({_uploadRateWarning.RequestsInLastHour}/{_uploadRateWarning.HourlyLimit})")
                        : "ОТПРАВКА В TELEGRAM";
                }
                else if (_isTransferring)
                {
                    header = _direction == TransferDirection.Download
                        ? "СКАЧИВАНИЕ ИЗ TELEGRAM"
                        : (isUploadRateWarningActive && _uploadRateWarning != null
                            ? $"ОТПРАВКА • ЗАМЕДЛЕНИЕ ({_uploadRateWarning.RequestsInLastHour}/{_uploadRateWarning.HourlyLimit})"
                            : "ОТПРАВКА В TELEGRAM");
                }
                else
                {
                    header = "TGRAMFS";
                }

                float titleY = ScalePxF(BaseTitleY, dpiScale);
                float titleHeight = titleFont.GetHeight(g) + ScalePxF(4f, dpiScale);
                g.DrawString(header, titleFont, titleBrush, new RectangleF(padX, titleY, availableWidth, titleHeight), ellipsisFormat);
            }

            // 3. Имя файла с плавной бегущей строкой (Marquee / Ping-Pong)
            using (var nameFont = new Font("Segoe UI", 9.5f, FontStyle.Bold))
            using (var nameBrush = new SolidBrush(Color.White))
            {
                string displayName;
                if (isFloodBannerVisible && activeFloodSlot != null)
                {
                    displayName = !string.IsNullOrEmpty(activeFloodSlot.FileName) ? activeFloodSlot.FileName : "Ограничение частоты запросов Telegram";
                }
                else if (isCaptionNoticeVisible && _captionRateNotice != null)
                {
                    displayName = _captionRateNotice.PendingQueueCount > 0
                        ? $"В очереди подписей: {_captionRateNotice.PendingQueueCount} шт."
                        : "Фоновое обновление подписей";
                }
                else if (isVirtualForwardVisible && activeBgForwardState != null)
                {
                    string doneStr = activeBgForwardState.CompletedCount.ToString("N0", RuNumberCulture);
                    string totalStr = Math.Max(activeBgForwardState.TotalCount, activeBgForwardState.CompletedCount).ToString("N0", RuNumberCulture);
                    if (activeBgForwardState.IsCompleted)
                    {
                        if (isChannelMigrationBanner)
                        {
                            displayName = !string.IsNullOrWhiteSpace(activeBgForwardState.TargetFolderName)
                                ? $"Папка «{activeBgForwardState.TargetFolderName}» ({totalStr})"
                                : $"Перемещено файлов: {totalStr}";
                        }
                        else
                        {
                            displayName = !string.IsNullOrWhiteSpace(activeBgForwardState.TargetFolderName)
                                ? $"Папка «{activeBgForwardState.TargetFolderName}» ({totalStr})"
                                : $"Скопировано файлов: {totalStr}";
                        }
                    }
                    else
                    {
                        if (isChannelMigrationBanner)
                        {
                            displayName = !string.IsNullOrWhiteSpace(activeBgForwardState.TargetFolderName)
                                ? $"Перемещение в папку «{activeBgForwardState.TargetFolderName}» ({doneStr} / {totalStr})"
                                : $"Фоновое перемещение ({doneStr} / {totalStr})";
                        }
                        else
                        {
                            displayName = !string.IsNullOrWhiteSpace(activeBgForwardState.TargetFolderName)
                                ? $"Фоновое копирование в папку «{activeBgForwardState.TargetFolderName}» ({doneStr} / {totalStr})"
                                : $"Фоновое копирование ({doneStr} / {totalStr})";
                        }
                    }
                }
                else
                {
                    displayName = string.IsNullOrEmpty(_currentFileName) ? "Готов к передаче" : _currentFileName;
                }

                float textX = padX;
                float textY = ScalePxF(BaseNameY, dpiScale);

                if (displayName != _marqueeLastFileName)
                {
                    _marqueeLastFileName = displayName;
                    _marqueeStartTime = DateTime.UtcNow;
                }

                // Замеряем точную физическую ширину текста
                var textSize = g.MeasureString(displayName, nameFont, PointF.Empty, StringFormat.GenericTypographic);
                float textWidth = textSize.Width;

                if (textWidth <= availableWidth || _isCompleted || (isVirtualForwardVisible && activeBgForwardState is { IsCompleted: true }))
                {
                    // Текст полностью помещается либо передача завершена — отрисовываем статично (с аккуратным многоточием при переполнении на финише)
                    float nameHeight = nameFont.GetHeight(g) + ScalePxF(4f, dpiScale);
                    g.DrawString(displayName, nameFont, nameBrush, new RectangleF(textX, textY, availableWidth, nameHeight), ellipsisFormat);
                }
                else
                {
                    // Бегущая строка (Marquee Ping-Pong):
                    // 1. Пауза 1.8 сек в начале (читаем имя)
                    // 2. Плавный скролл влево со скоростью 32 px/сек (масштабируется под DPI)
                    // 3. Пауза 1.8 сек в конце (читаем расширение и часть)
                    // 4. Плавный возврат на старт
                    float maxScroll = textWidth - availableWidth + ScalePxF(BaseMarqueeEndGap, dpiScale);
                    float pauseStartMs = 1800f;
                    float scrollSpeed = ScalePxF(BaseScrollSpeedPxPerSec, dpiScale);
                    float scrollDurationMs = (maxScroll / scrollSpeed) * 1000f;
                    float pauseEndMs = 1800f;
                    float returnDurationMs = (maxScroll / (scrollSpeed * 1.5f)) * 1000f;
                    float totalCycleMs = pauseStartMs + scrollDurationMs + pauseEndMs + returnDurationMs;

                    float elapsedMs = (float)(DateTime.UtcNow - _marqueeStartTime).TotalMilliseconds % totalCycleMs;
                    float scrollOffset;

                    if (elapsedMs < pauseStartMs)
                    {
                        scrollOffset = 0f;
                    }
                    else if (elapsedMs < pauseStartMs + scrollDurationMs)
                    {
                        scrollOffset = ((elapsedMs - pauseStartMs) / scrollDurationMs) * maxScroll;
                    }
                    else if (elapsedMs < pauseStartMs + scrollDurationMs + pauseEndMs)
                    {
                        scrollOffset = maxScroll;
                    }
                    else
                    {
                        float returnProgress = (elapsedMs - (pauseStartMs + scrollDurationMs + pauseEndMs)) / returnDurationMs;
                        scrollOffset = maxScroll * (1f - returnProgress);
                    }

                    var oldClip = g.Clip;
                    float clipTopPad = ScalePxF(2f, dpiScale);
                    float clipHeight = Math.Max(ScalePxF(22f, dpiScale), nameFont.GetHeight(g) + ScalePxF(4f, dpiScale));
                    g.SetClip(new RectangleF(textX, textY - clipTopPad, availableWidth, clipHeight));
                    g.DrawString(displayName, nameFont, nameBrush, textX - scrollOffset, textY, StringFormat.GenericTypographic);
                    g.Clip = oldClip;
                }
            }

            // 4. Шкала прогресса
            int barX = (int)Math.Round(padX);
            int barY = ScalePx(BaseBarY, dpiScale);
            int barWidth = Math.Max(10, Width - barX * 2);
            int barHeight = ScalePx(BaseBarHeight, dpiScale);
            int barRadius = Math.Min(barHeight / 2, ScalePx(BaseBarCornerRadius, dpiScale));
            int minFillWidth = Math.Max(ScalePx(BaseMinFillWidth, dpiScale), barRadius * 2);
            int percent = 0;

            double floodRemainingSec = isFloodBannerVisible && activeFloodSlot != null
                ? Math.Max(0, (activeFloodSlot.WaitUntilUtc - DateTime.UtcNow).TotalSeconds)
                : 0;
            double rateRemainingSec = isRateWaitVisible
                ? Math.Max(0, (_rateWaitUntilUtc - DateTime.UtcNow).TotalSeconds)
                : 0;

            if (isFloodBannerVisible && activeFloodSlot != null)
            {
                int initialSec = Math.Max(1, activeFloodSlot.InitialSeconds);
                percent = (int)Math.Clamp(Math.Ceiling((floodRemainingSec / initialSec) * 100.0), 1, 100);
            }
            else if (isRateWaitVisible)
            {
                int initialSec = Math.Max(1, _rateWaitInitialSeconds);
                percent = (int)Math.Clamp(Math.Ceiling((rateRemainingSec / initialSec) * 100.0), 1, 100);
            }
            else if (isCaptionNoticeVisible && _captionRateNotice != null)
            {
                int limit = Math.Max(1, _captionRateNotice.HourlyLimit);
                percent = (int)Math.Clamp(Math.Round((_captionRateNotice.RequestsInLastHour * 100.0) / limit), 1, 100);
            }
            else if (isVirtualForwardVisible && activeBgForwardState != null)
            {
                if (activeBgForwardState.IsCompleted)
                {
                    percent = 100;
                }
                else if (activeBgForwardState.TotalCount > 0)
                {
                    percent = (int)Math.Clamp((activeBgForwardState.CompletedCount * 100L) / activeBgForwardState.TotalCount, 1, 100);
                }
                else
                {
                    percent = 5;
                }
            }
            else if (_isCompleted)
            {
                percent = 100;
            }
            else if (_isMetadata)
            {
                percent = _totalBytes > 0 ? Math.Max(20, (int)Math.Min(100, (_currentBytes * 100) / Math.Min(_totalBytes, 262144))) : 50;
            }
            else if (_totalBytes > 0)
            {
                percent = (int)Math.Min(100, Math.Max(0, (_currentBytes * 100) / _totalBytes));
            }

            using (var barBgPath = GetRoundedRect(new Rectangle(barX, barY, barWidth, barHeight), barRadius))
            {
                using (var bgBrush = new SolidBrush(Color.FromArgb(51, 65, 85))) // Slate 700
                {
                    g.FillPath(bgBrush, barBgPath);
                }
            }

            if (percent > 0)
            {
                int fillWidth = Math.Min(barWidth, Math.Max(minFillWidth, (barWidth * percent) / 100));
                using (var fillPath = GetRoundedRect(new Rectangle(barX, barY, fillWidth, barHeight), barRadius))
                {
                    Color startColor;
                    Color endColor;

                    if (isFloodBannerVisible && activeFloodSlot != null)
                    {
                        if (activeFloodSlot.IsUploadStopped)
                        {
                            startColor = Color.FromArgb(239, 68, 68);  // Red 500
                            endColor = Color.FromArgb(249, 115, 22);   // Orange 500
                        }
                        else
                        {
                            startColor = Color.FromArgb(245, 158, 11); // Amber 500
                            endColor = Color.FromArgb(250, 204, 21);   // Yellow 400
                        }
                    }
                    else if (isRateWaitVisible || isCaptionNoticeVisible)
                    {
                        startColor = Color.FromArgb(245, 158, 11); // Amber 500
                        endColor = Color.FromArgb(250, 204, 21);   // Yellow 400
                    }
                    else if (isVirtualForwardVisible && activeBgForwardState != null)
                    {
                        if (activeBgForwardState.IsCompleted)
                        {
                            startColor = Color.FromArgb(34, 197, 94);  // Green 500
                            endColor = Color.FromArgb(74, 222, 128);   // Green 400
                        }
                        else if (activeBgForwardState.DelayMs > 0 || activeBgForwardState.IsQuotaCapPause)
                        {
                            startColor = Color.FromArgb(245, 158, 11); // Amber 500
                            endColor = Color.FromArgb(250, 204, 21);   // Yellow 400
                        }
                        else if (isChannelMigrationBanner)
                        {
                            startColor = Color.FromArgb(14, 165, 233); // Sky 500
                            endColor = Color.FromArgb(99, 102, 241);   // Indigo 500
                        }
                        else
                        {
                            startColor = Color.FromArgb(34, 197, 94);  // Green Emerald 500
                            endColor = Color.FromArgb(56, 189, 248);   // Sky 400
                        }
                    }
                    else if (_isMetadata)
                    {
                        startColor = Color.FromArgb(14, 165, 233); // Sky 500
                        endColor = Color.FromArgb(56, 189, 248);   // Sky 400
                    }
                    else if (_direction == TransferDirection.Download)
                    {
                        startColor = Color.FromArgb(245, 158, 11); // Amber 500
                        endColor = Color.FromArgb(251, 191, 36);   // Amber 400
                    }
                    else
                    {
                        startColor = Color.FromArgb(34, 197, 94);  // Green Emerald 500
                        endColor = Color.FromArgb(56, 189, 248);   // Sky 400
                    }

                    using (var fillBrush = new LinearGradientBrush(
                        new Rectangle(barX, barY, barWidth, barHeight),
                        startColor,
                        endColor,
                        0f))
                    {
                        g.FillPath(fillBrush, fillPath);
                    }
                }
            }

            // 5. Детальная статистика (МБ, процент, скорость или обратный отсчёт FLOOD_WAIT)
            using (var statsFont = new Font("Segoe UI", 8.25f, FontStyle.Regular))
            using (var statsBrush = new SolidBrush(Color.FromArgb(203, 213, 225))) // Slate 300
            {
                string stats;
                if (isFloodBannerVisible && activeFloodSlot != null)
                {
                    int secLeft = Math.Max(1, (int)Math.Ceiling(floodRemainingSec));
                    string timerText = secLeft >= 60
                        ? $"{secLeft / 60:D2}:{secLeft % 60:D2} ({secLeft} сек)"
                        : $"{secLeft} сек";
                    DateTime untilLocal = activeFloodSlot.WaitUntilUtc.ToLocalTime();
                    if (activeFloodSlot.IsUploadStopped)
                    {
                        stats = activeFloodSlot.IsPremiumWait
                            ? $"Лимит без Premium: {timerText} • Стоп до {untilLocal:HH:mm:ss}"
                            : $"Лимит Telegram: {timerText} • Стоп до {untilLocal:HH:mm:ss}";
                    }
                    else if (activeFloodSlot.IsPremiumWait)
                    {
                        stats = activeFloodSlot.Scope switch
                        {
                            FloodWaitScope.Caption or FloodWaitScope.Background or FloodWaitScope.Forward =>
                                $"Лимит без Premium: {timerText} • До {untilLocal:HH:mm:ss}",
                            _ => $"Лимит без Premium: {timerText} • Продолжится само"
                        };
                    }
                    else
                    {
                        stats = activeFloodSlot.Scope switch
                        {
                            FloodWaitScope.Caption => $"Пауза: {timerText} • До {untilLocal:HH:mm:ss} • Диск активен",
                            FloodWaitScope.Background => $"Пауза: {timerText} • До {untilLocal:HH:mm:ss} • Диск активен",
                            FloodWaitScope.Forward => $"Пауза: {timerText} • До {untilLocal:HH:mm:ss} • Диск активен",
                            _ => $"Ожидание Telegram: {timerText} • Продолжится само"
                        };
                    }
                }
                else if (isRateWaitVisible && _uploadRateWarning != null)
                {
                    int secLeft = Math.Max(1, (int)Math.Ceiling(rateRemainingSec));
                    if (_uploadRateWarning.IsCapWait)
                    {
                        string timerText = secLeft >= 60
                            ? $"{secLeft / 60:D2}:{secLeft % 60:D2}"
                            : $"{secLeft} сек";
                        DateTime resetUtc = _uploadRateWarning.WaitUntilUtc
                            ?? _uploadRateWarning.WindowResetAtUtc
                            ?? DateTime.UtcNow.AddSeconds(secLeft);
                        string resetTimeText = resetUtc.ToLocalTime().ToString("HH:mm:ss");
                        string limitStr = _uploadRateWarning.HourlyLimit.ToString("N0", RuNumberCulture);
                        stats = $"Приблизились к потолку {limitStr} • Сброс в {resetTimeText} ({timerText})";
                    }
                    else
                    {
                        string resetHint = _uploadRateWarning.WindowResetAtUtc.HasValue
                            ? $" • Сброс в {_uploadRateWarning.WindowResetAtUtc.Value.ToLocalTime():HH:mm:ss}"
                            : string.Empty;
                        string rateTargetLabel = _uploadRateWarning.IsForward ? "пересылки" : "отправка";
                        stats = $"Пауза {secLeft} сек ({rateTargetLabel}){resetHint}";
                    }
                }
                else if (isCaptionNoticeVisible && _captionRateNotice != null)
                {
                    if (_captionRateNotice.IsCapPaused)
                    {
                        string resetHint = _captionRateNotice.WindowResetAtUtc.HasValue
                            ? $" • Сброс в {_captionRateNotice.WindowResetAtUtc.Value.ToLocalTime():HH:mm:ss}"
                            : string.Empty;
                        stats = $"Резерв квоты под отправку{resetHint}";
                    }
                    else
                    {
                        double delaySec = _captionRateNotice.DelayMs / 1000.0;
                        string resetHint = _captionRateNotice.WindowResetAtUtc.HasValue
                            ? $" • Сброс в {_captionRateNotice.WindowResetAtUtc.Value.ToLocalTime():HH:mm:ss}"
                            : string.Empty;
                        stats = $"Пауза {delaySec:0.#} сек между подписями{resetHint}";
                    }
                }
                else if (isVirtualForwardVisible && activeBgForwardState != null)
                {
                    if (activeBgForwardState.IsCompleted)
                    {
                        stats = isChannelMigrationBanner
                            ? $"Все файлы перенесены в Telegram ({activeBgForwardState.CompletedCount.ToString("N0", RuNumberCulture)} шт.) ✔"
                            : $"Все файлы сохранены в Telegram ({activeBgForwardState.CompletedCount.ToString("N0", RuNumberCulture)} шт.) ✔";
                    }
                    else
                    {
                        int totalSafe = Math.Max(activeBgForwardState.TotalCount, activeBgForwardState.CompletedCount);
                        int remCount = Math.Max(0, totalSafe - activeBgForwardState.CompletedCount);
                        string remStr = remCount.ToString("N0", RuNumberCulture);
                        double pauseRemainingSec = activeBgForwardState.PauseUntilUtc.HasValue
                            ? Math.Max(0, (activeBgForwardState.PauseUntilUtc.Value - DateTime.UtcNow).TotalSeconds)
                            : 0;
                        if (activeBgForwardState.IsQuotaCapPause && activeBgForwardState.PauseUntilUtc.HasValue && pauseRemainingSec > 0)
                        {
                            int secLeft = Math.Max(1, (int)Math.Ceiling(pauseRemainingSec));
                            string timerText = secLeft >= 60
                                ? $"{secLeft / 60:D2}:{secLeft % 60:D2}"
                                : $"{secLeft} сек";
                            string resetTimeText = activeBgForwardState.PauseUntilUtc.Value.ToLocalTime().ToString("HH:mm:ss");
                            string limitStr = activeBgForwardState.HourlyLimit.ToString("N0", RuNumberCulture);
                            stats = $"Приблизились к потолку {limitStr} • Сброс в {resetTimeText} ({timerText})";
                        }
                        else if (pauseRemainingSec > 0)
                        {
                            int secLeft = Math.Max(1, (int)Math.Ceiling(pauseRemainingSec));
                            stats = $"Готово: {percent}% • Осталось файлов: {remStr} • Пауза {secLeft} сек";
                        }
                        else
                        {
                            stats = $"Готово: {percent}% • Осталось файлов: {remStr}";
                        }
                    }
                }
                else if (_isFloodRecovered)
                {
                    stats = _isFloodRecoveredIsPremium ? "Таймер FLOOD_PREMIUM_WAIT истёк ✔" : "Таймер FLOOD_WAIT истёк ✔";
                }
                else if (_isCompleted)
                {
                    if (_isMetadata)
                    {
                        stats = "Свойства файла успешно получены ✔";
                    }
                    else if (isUploadRateWarningActive && _uploadRateWarning != null)
                    {
                        double delaySec = _uploadRateWarning.DelayMs / 1000.0;
                        stats = $"Сохранено ✔ • Пауза перед следующим: {delaySec:0.#} сек";
                    }
                    else
                    {
                        stats = _direction == TransferDirection.Download 
                            ? "Файл успешно получен из Telegram ✔" 
                            : "Файл успешно сохранен в Telegram ✔";
                    }
                }
                else if (_isMetadata)
                {
                    stats = $"Чтение свойств и тегов... ({FormatBytes(_currentBytes)})";
                }
                else if (_isFinalizing)
                {
                    stats = "Финализация сообщения в канале... ⏳";
                }
                else if (_isTransferring && _totalBytes > 0)
                {
                    string currStr = FormatBytes(_currentBytes);
                    string totalStr = FormatBytes(_totalBytes);
                    string speedStr = FormatDualSpeed(_bytesPerSecond);
                    string etaStr = FormatEta(_bytesPerSecond, _totalBytes - _currentBytes);
                    stats = $"{currStr} из {totalStr} ({percent}%)";
                    if (!string.IsNullOrEmpty(speedStr))
                    {
                        stats += $" • {speedStr}";
                    }
                    if (!string.IsNullOrEmpty(etaStr))
                    {
                        stats += $" • {etaStr}";
                    }
                }
                else if (_isTransferring)
                {
                    string speedStr = FormatDualSpeed(_bytesPerSecond);
                    stats = $"Передано: {FormatBytes(_currentBytes)}";
                    if (!string.IsNullOrEmpty(speedStr))
                    {
                        stats += $" • {speedStr}";
                    }
                }
                else
                {
                    stats = "Все файлы синхронизированы ✔";
                }

                float statsY = ScalePxF(BaseStatsY, dpiScale);
                float statsHeight = statsFont.GetHeight(g) + ScalePxF(4f, dpiScale);
                g.DrawString(stats, statsFont, statsBrush, new RectangleF(padX, statsY, availableWidth, statsHeight), ellipsisFormat);
            }
        }

        private static string FormatEta(double bytesPerSecond, long remainingBytes)
        {
            if (bytesPerSecond < 1024 || remainingBytes <= 0) return string.Empty;

            double totalSeconds = remainingBytes / bytesPerSecond;
            if (totalSeconds < 0 || double.IsNaN(totalSeconds) || double.IsInfinity(totalSeconds)) return string.Empty;

            long sec = (long)Math.Round(totalSeconds);
            long hours = sec / 3600;
            long minutes = (sec % 3600) / 60;
            long seconds = sec % 60;

            return $"~{hours:D2}:{minutes:D2}:{seconds:D2}";
        }

        private static string FormatDualSpeed(double bytesPerSecond)
        {
            if (bytesPerSecond < 1024) return string.Empty;

            // 1. Сетевая скорость в битах/с (Мбит/с, кбит/с)
            double bitsPerSec = bytesPerSecond * 8.0;
            string bitsStr = bitsPerSec >= 1_000_000
                ? $"{(bitsPerSec / 1_000_000.0):F1} Мбит/с"
                : $"{(bitsPerSec / 1_000.0):F0} кбит/с";

            // 2. Скорость полезных данных в байтах/с (МБ/с, КБ/с)
            string bytesStr = bytesPerSecond >= 1024 * 1024
                ? $"{(bytesPerSecond / (1024.0 * 1024.0)):F1} МБ/с"
                : $"{(bytesPerSecond / 1024.0):F1} КБ/с";

            return $"{bitsStr} ({bytesStr})";
        }

        private static string FormatBytes(long bytes)
        {
            return AppLogger.FormatBytes(bytes);
        }

        private static GraphicsPath GetRoundedRect(Rectangle bounds, int radius)
        {
            int diameter = radius * 2;
            var path = new GraphicsPath();
            var arc = new Rectangle(bounds.Location, new Size(diameter, diameter));

            path.AddArc(arc, 180, 90);
            arc.X = bounds.Right - diameter;
            path.AddArc(arc, 270, 90);
            arc.Y = bounds.Bottom - diameter;
            path.AddArc(arc, 0, 90);
            arc.X = bounds.Left;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _updateTimer.Dispose();
                _hideCheckTimer.Dispose();
                _completionTimer.Dispose();
                _floodCountdownTimer.Dispose();
                _captionNoticeTimer.Dispose();
                _backgroundForwardTimer.Dispose();
                _restrictionWatchdogTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
