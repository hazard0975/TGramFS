using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using TGramFS.Database;
using TGramFS.Services;

namespace TGramFS.UI
{
    /// <summary>
    /// Окно мониторинга и паузы фоновых очередей и передач TGramFS (Задачи → Папки/Группы).
    /// Поддерживает динамическое High-DPI масштабирование и неблокирующее обновление.
    /// </summary>
    public class BackgroundTasksForm : Form
    {
        private readonly NodeRepository _repository;
        private readonly TelegramService _telegramService;
        private static readonly CultureInfo RuCulture = CultureInfo.GetCultureInfo("ru-RU");

        private const int BaseClientWidth = 860;
        private const int BaseClientHeight = 520;
        private const int BaseMinWidth = 680;
        private const int BaseMinHeight = 400;
        private const int BaseLeftPanelWidth = 330;
        private const int BaseLeftPanelMin = 260;
        private const int BaseRightPanelMin = 320;

        private readonly List<Action<float>> _dpiScalers = new();
        private float _currentDpiScale = 1.0f;

        private Label _lblTotalSummary = null!;
        private Button _btnToggleAllPause = null!;
        private Button _btnRefresh = null!;
        private Button _btnClose = null!;

        private SplitContainer _split = null!;
        private DoubleBufferedListView _lvTasks = null!;
        private Panel _rightHeaderPanel = null!;
        private Label _lblTaskTitle = null!;
        private Label _lblTaskState = null!;
        private Button _btnTaskPause = null!;
        private DoubleBufferedListView _lvDetails = null!;
        private Label _lblEmptyDetails = null!;

        private readonly System.Windows.Forms.Timer _refreshTimer;
        private BackgroundTaskKind _selectedKind = BackgroundTaskKind.Captions;
        private BackgroundTaskKind? _lastRenderedDetailsKind;
        private BackgroundTasksSnapshot? _lastSnapshot;
        private int _isRefreshingFlag = 0;

        private sealed class TaskDescriptor
        {
            public BackgroundTaskKind Kind { get; init; }
            public string Title { get; init; } = string.Empty;
        }

        private static readonly TaskDescriptor[] TaskDescriptors =
        {
            new() { Kind = BackgroundTaskKind.Captions, Title = "Обновление подписей" },
            new() { Kind = BackgroundTaskKind.VirtualForwards, Title = "Копирование файлов" },
            new() { Kind = BackgroundTaskKind.Deletions, Title = "Удаление" },
            new() { Kind = BackgroundTaskKind.ChannelMigrations, Title = "Миграция каналов" },
            new() { Kind = BackgroundTaskKind.Uploads, Title = "Загрузка" },
            new() { Kind = BackgroundTaskKind.Downloads, Title = "Скачивание" },
            new() { Kind = BackgroundTaskKind.Limits, Title = "Ограничения и лимиты" }
        };

        public BackgroundTasksForm(
            NodeRepository repository,
            TelegramService telegramService,
            BackgroundTaskKind? initialTask = null)
        {
            _repository = repository;
            _telegramService = telegramService;
            if (initialTask.HasValue)
            {
                _selectedKind = initialTask.Value;
            }

            InitializeComponents();

            _refreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _refreshTimer.Tick += async (s, e) =>
            {
                if (Visible && WindowState != FormWindowState.Minimized)
                {
                    await RefreshDataAsync();
                }
            };
        }

        private void RegisterDpiScaler(Action<float> scaler) => _dpiScalers.Add(scaler);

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

        private void UpdateFormClientSize(float dpiScale)
        {
            int targetW = UITheme.Scale(BaseClientWidth, dpiScale);
            int targetH = UITheme.Scale(BaseClientHeight, dpiScale);

            Rectangle workingArea = IsHandleCreated
                ? Screen.FromHandle(Handle).WorkingArea
                : Screen.FromPoint(Cursor.Position).WorkingArea;

            Size nonClient = Size - ClientSize;
            int maxW = Math.Max(460, workingArea.Width - Math.Max(0, nonClient.Width));
            int maxH = Math.Max(340, workingArea.Height - Math.Max(0, nonClient.Height));

            MinimumSize = new Size(
                Math.Min(UITheme.Scale(BaseMinWidth, dpiScale), maxW),
                Math.Min(UITheme.Scale(BaseMinHeight, dpiScale), maxH));

            ClientSize = new Size(Math.Min(targetW, maxW), Math.Min(targetH, maxH));
        }

        private void UpdateSplitMetrics(float dpiScale)
        {
            if (_split == null || _split.IsDisposed || _split.Width <= 0) return;

            int desiredMin1 = UITheme.Scale(BaseLeftPanelMin, dpiScale);
            int desiredMin2 = UITheme.Scale(BaseRightPanelMin, dpiScale);
            int totalW = _split.Width - _split.SplitterWidth;

            if (totalW <= 40) return;

            if (desiredMin1 + desiredMin2 > totalW)
            {
                desiredMin1 = Math.Max(80, (int)(totalW * 0.35f));
                desiredMin2 = Math.Max(80, totalW - desiredMin1);
            }

            _split.Panel1MinSize = desiredMin1;
            _split.Panel2MinSize = desiredMin2;

            int desiredDist = UITheme.Scale(BaseLeftPanelWidth, dpiScale);
            int minAllowed = _split.Panel1MinSize;
            int maxAllowed = Math.Max(minAllowed, totalW - _split.Panel2MinSize);
            _split.SplitterDistance = Math.Clamp(desiredDist, minAllowed, maxAllowed);
        }

        private void ApplyDpiScale(float dpiScale)
        {
            if (dpiScale <= 0f) dpiScale = 1.0f;
            _currentDpiScale = dpiScale;

            SuspendLayout();
            try
            {
                UpdateFormClientSize(dpiScale);
                foreach (var scaler in _dpiScalers)
                {
                    scaler(dpiScale);
                }
                UpdateSplitMetrics(dpiScale);
                ResizeTasksColumns();
                ResizeDetailsColumns();
            }
            finally
            {
                ResumeLayout(true);
                PerformLayout();
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            float actualScale = GetDpiScale();
            if (Math.Abs(actualScale - _currentDpiScale) > 0.01f)
            {
                ApplyDpiScale(actualScale);
            }
            else
            {
                UpdateFormClientSize(actualScale);
                UpdateSplitMetrics(actualScale);
                ResizeTasksColumns();
                ResizeDetailsColumns();
            }

            _ = RefreshDataAsync();
            _refreshTimer.Start();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ResizeTasksColumns();
            ResizeDetailsColumns();
            UpdateRightHeaderWrapWidth();
            _refreshTimer.Start();
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            float newScale = e.DeviceDpiNew > 0 ? e.DeviceDpiNew / 96f : GetDpiScale();
            if (Math.Abs(newScale - _currentDpiScale) > 0.01f)
            {
                ApplyDpiScale(newScale);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _refreshTimer.Stop();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _refreshTimer?.Dispose();
            }
            base.Dispose(disposing);
        }

        public void SelectTaskKind(BackgroundTaskKind kind)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => SelectTaskKind(kind)));
                return;
            }

            _selectedKind = kind;
            for (int i = 0; i < _lvTasks.Items.Count; i++)
            {
                if (_lvTasks.Items[i].Tag is BackgroundTaskKind itemKind && itemKind == kind)
                {
                    _lvTasks.Items[i].Selected = true;
                    _lvTasks.Items[i].Focused = true;
                    _lvTasks.EnsureVisible(i);
                    break;
                }
            }
            _ = RefreshDataAsync();
        }

        private void InitializeComponents()
        {
            Text = "TGramFS — Фоновые задачи";
            Icon = AppIconHelper.GetAppIcon();
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            Font = UITheme.BaseFont;
            MaximizeBox = true;
            MinimizeBox = true;

            // === Верхняя панель (счётчик и общие кнопки) ===
            var topBar = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                ColumnCount = 3,
                RowCount = 1,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = UITheme.BackgroundLight
            };
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _lblTotalSummary = new Label
            {
                Text = "Всего в работе: 0",
                AutoSize = true,
                Font = UITheme.HeaderFont,
                ForeColor = UITheme.TextMain,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _btnToggleAllPause = UIFactory.CreateButton(
                "Пауза всех",
                (s, e) => ToggleAllPauseClicked(),
                width: 145,
                registerScaler: RegisterDpiScaler);

            _btnRefresh = UIFactory.CreateButton(
                "Обновить",
                async (s, e) => await RefreshDataAsync(),
                width: 110,
                registerScaler: RegisterDpiScaler);

            RegisterDpiScaler(scale =>
            {
                topBar.Padding = UITheme.Scale(new Padding(12, 8, 12, 8), scale);
                _lblTotalSummary.Margin = UITheme.Scale(new Padding(0, 2, 12, 2), scale);
                _btnToggleAllPause.Margin = UITheme.Scale(new Padding(0, 0, 8, 0), scale);
                _btnRefresh.Margin = Padding.Empty;
            });

            topBar.Controls.Add(_lblTotalSummary, 0, 0);
            topBar.Controls.Add(_btnToggleAllPause, 1, 0);
            topBar.Controls.Add(_btnRefresh, 2, 0);

            var topDivider = new Panel
            {
                Dock = DockStyle.Top,
                Height = 1,
                BackColor = UITheme.BorderLight
            };

            // === Основная область (SplitContainer: Задачи | Папки/Группы) ===
            _split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                FixedPanel = FixedPanel.Panel1,
                BackColor = UITheme.BorderLight
            };
            _split.Panel1.BackColor = SystemColors.Window;
            _split.Panel2.BackColor = SystemColors.Window;
            RegisterDpiScaler(scale =>
            {
                _split.SplitterWidth = Math.Max(4, UITheme.Scale(5, scale));
                _split.Padding = UITheme.Scale(new Padding(10, 8, 10, 4), scale);
            });

            // Левая панель: Список фоновых задач
            var leftPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = SystemColors.Window
            };
            leftPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            leftPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            leftPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            var lblLeftTitle = new Label
            {
                Text = "Фоновые задачи",
                AutoSize = true,
                Font = UITheme.BoldFont,
                ForeColor = UITheme.TextMain
            };
            RegisterDpiScaler(scale =>
            {
                leftPanel.Padding = UITheme.Scale(new Padding(0, 0, 4, 0), scale);
                lblLeftTitle.Margin = UITheme.Scale(new Padding(0, 0, 0, 6), scale);
            });

            _lvTasks = new DoubleBufferedListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                MultiSelect = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
                Font = UITheme.BaseFont
            };
            _lvTasks.Columns.Add("Задача", 145);
            _lvTasks.Columns.Add("Кол-во", 62, HorizontalAlignment.Right);
            _lvTasks.Columns.Add("Статус", 80);

            foreach (var desc in TaskDescriptors)
            {
                var item = new ListViewItem(desc.Title)
                {
                    Tag = desc.Kind,
                    UseItemStyleForSubItems = false
                };
                item.SubItems.Add("0");
                item.SubItems.Add("Пусто");
                if (desc.Kind == _selectedKind)
                {
                    item.Selected = true;
                    item.Focused = true;
                }
                _lvTasks.Items.Add(item);
            }

            _lvTasks.SelectedIndexChanged += async (s, e) =>
            {
                if (_lvTasks.SelectedItems.Count > 0 && _lvTasks.SelectedItems[0].Tag is BackgroundTaskKind kind)
                {
                    if (_selectedKind != kind)
                    {
                        _selectedKind = kind;
                        await RefreshDataAsync();
                    }
                }
            };
            _lvTasks.SizeChanged += (s, e) => ResizeTasksColumns();

            leftPanel.Controls.Add(lblLeftTitle, 0, 0);
            leftPanel.Controls.Add(_lvTasks, 0, 1);
            _split.Panel1.Controls.Add(leftPanel);

            // Правая панель: Заголовок задачи + Пауза + Список папок/групп
            var rightPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = SystemColors.Window
            };
            rightPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            rightPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            RegisterDpiScaler(scale => rightPanel.Padding = UITheme.Scale(new Padding(6, 0, 0, 0), scale));

            _rightHeaderPanel = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink
            };

            var rightHeaderGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                ColumnCount = 2,
                RowCount = 2,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink
            };
            rightHeaderGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            rightHeaderGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rightHeaderGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rightHeaderGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _lblTaskTitle = new Label
            {
                Text = "Обновление подписей",
                AutoSize = true,
                Font = UITheme.HeaderFont,
                ForeColor = UITheme.TextMain
            };

            _lblTaskState = new Label
            {
                Text = "Состояние: Ожидание",
                AutoSize = true,
                Font = UITheme.SmallFont,
                ForeColor = UITheme.TextMuted
            };

            _btnTaskPause = UIFactory.CreateButton(
                "Пауза",
                (s, e) => ToggleSelectedTaskPauseClicked(),
                width: 125,
                registerScaler: RegisterDpiScaler);

            RegisterDpiScaler(scale =>
            {
                rightHeaderGrid.Margin = UITheme.Scale(new Padding(0, 0, 0, 6), scale);
                _lblTaskTitle.Margin = UITheme.Scale(new Padding(0, 0, 8, 2), scale);
                _lblTaskState.Margin = UITheme.Scale(new Padding(0, 0, 8, 6), scale);
                _btnTaskPause.Margin = UITheme.Scale(new Padding(0, 0, 0, 4), scale);
                UpdateRightHeaderWrapWidth();
            });

            rightHeaderGrid.Controls.Add(_lblTaskTitle, 0, 0);
            rightHeaderGrid.Controls.Add(_btnTaskPause, 1, 0);
            rightHeaderGrid.SetRowSpan(_btnTaskPause, 2);
            rightHeaderGrid.Controls.Add(_lblTaskState, 0, 1);
            rightHeaderGrid.SizeChanged += (s, e) => UpdateRightHeaderWrapWidth();
            _rightHeaderPanel.Controls.Add(rightHeaderGrid);

            var detailsContainer = new Panel
            {
                Dock = DockStyle.Fill
            };

            _lvDetails = new DoubleBufferedListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                MultiSelect = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
                Font = UITheme.BaseFont
            };
            ConfigureDetailColumns(_selectedKind);
            _lvDetails.SizeChanged += (s, e) => ResizeDetailsColumns();

            _lblEmptyDetails = new Label
            {
                Text = "В этой задаче сейчас нет активных элементов",
                AutoSize = false,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = UITheme.BaseFont,
                ForeColor = UITheme.TextMuted,
                BackColor = SystemColors.Window,
                Visible = false
            };

            detailsContainer.Controls.Add(_lvDetails);
            detailsContainer.Controls.Add(_lblEmptyDetails);
            _lblEmptyDetails.BringToFront();

            rightPanel.Controls.Add(_rightHeaderPanel, 0, 0);
            rightPanel.Controls.Add(detailsContainer, 0, 1);
            _split.Panel2.Controls.Add(rightPanel);

            // === Нижняя панель с кнопкой Закрыть ===
            _btnClose = UIFactory.CreateButton("Закрыть", (s, e) => Close(), registerScaler: RegisterDpiScaler);
            var bottomBar = new TableLayoutPanel
            {
                Dock = DockStyle.Bottom,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = SystemColors.Control
            };
            bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115f));
            _btnClose.Dock = DockStyle.Fill;
            bottomBar.Controls.Add(_btnClose, 1, 0);

            RegisterDpiScaler(scale =>
            {
                bottomBar.Height = UITheme.Scale(44, scale);
                bottomBar.Padding = UITheme.Scale(new Padding(12, 6, 12, 6), scale);
                bottomBar.ColumnStyles[1].Width = UITheme.Scale(115, scale);
                _btnClose.Height = UITheme.Scale(28, scale);
                _btnClose.MinimumSize = new Size(UITheme.Scale(110, scale), UITheme.Scale(28, scale));
            });

            Controls.Add(_split);
            Controls.Add(topDivider);
            Controls.Add(topBar);
            Controls.Add(bottomBar);

            CancelButton = _btnClose;
            ApplyDpiScale(GetDpiScale());
        }

        private void UpdateRightHeaderWrapWidth()
        {
            if (_lblTaskState == null || _rightHeaderPanel == null || _btnTaskPause == null) return;
            int btnWidth = _btnTaskPause.Visible ? _btnTaskPause.Width + UITheme.Scale(16, _currentDpiScale) : 0;
            int avail = _rightHeaderPanel.ClientSize.Width - btnWidth;
            int minWrap = UITheme.Scale(160, _currentDpiScale);
            int maxW = Math.Max(minWrap, avail);
            _lblTaskTitle.MaximumSize = new Size(maxW, 0);
            _lblTaskState.MaximumSize = new Size(maxW, 0);
        }

        private void ResizeTasksColumns()
        {
            if (_lvTasks == null || _lvTasks.Columns.Count < 3 || _lvTasks.ClientSize.Width <= 20) return;
            int totalW = Math.Max(120, _lvTasks.ClientSize.Width - 4);
            int countW = Math.Clamp((int)(totalW * 0.18), UITheme.Scale(52, _currentDpiScale), UITheme.Scale(72, _currentDpiScale));
            int statusW = Math.Clamp((int)(totalW * 0.27), UITheme.Scale(78, _currentDpiScale), UITheme.Scale(110, _currentDpiScale));
            int titleW = Math.Max(UITheme.Scale(130, _currentDpiScale), totalW - countW - statusW);

            _lvTasks.Columns[0].Width = titleW;
            _lvTasks.Columns[1].Width = countW;
            _lvTasks.Columns[2].Width = statusW;
        }

        private void ConfigureDetailColumns(BackgroundTaskKind kind)
        {
            if (_lastRenderedDetailsKind == kind && _lvDetails.Columns.Count == 3)
            {
                return;
            }
            _lastRenderedDetailsKind = kind;

            _lvDetails.BeginUpdate();
            try
            {
                _lvDetails.Items.Clear();
                _lvDetails.Columns.Clear();

                switch (kind)
                {
                    case BackgroundTaskKind.Deletions:
                        _lvDetails.Columns.Add("Канал хранилища", 280);
                        _lvDetails.Columns.Add("Сообщений", 95, HorizontalAlignment.Right);
                        _lvDetails.Columns.Add("Статус", 110);
                        break;
                    case BackgroundTaskKind.Uploads:
                    case BackgroundTaskKind.Downloads:
                        _lvDetails.Columns.Add("Файл и папка", 280);
                        _lvDetails.Columns.Add("Прогресс", 115, HorizontalAlignment.Right);
                        _lvDetails.Columns.Add("Статус", 110);
                        break;
                    case BackgroundTaskKind.Limits:
                        _lvDetails.Columns.Add("Контур / Ограничение", 250);
                        _lvDetails.Columns.Add("Значение", 125, HorizontalAlignment.Right);
                        _lvDetails.Columns.Add("Статус", 130);
                        break;
                    default:
                        _lvDetails.Columns.Add("Папка", 290);
                        _lvDetails.Columns.Add("Файлов", 90, HorizontalAlignment.Right);
                        _lvDetails.Columns.Add("Статус", 115);
                        break;
                }
            }
            finally
            {
                _lvDetails.EndUpdate();
            }

            ResizeDetailsColumns();
        }

        private void ResizeDetailsColumns()
        {
            if (_lvDetails == null || _lvDetails.Columns.Count < 3 || _lvDetails.ClientSize.Width <= 20) return;
            int totalW = Math.Max(160, _lvDetails.ClientSize.Width - 4);
            double col2Ratio = _lastRenderedDetailsKind == BackgroundTaskKind.Limits ? 0.19 : 0.22;
            double col3Ratio = _lastRenderedDetailsKind == BackgroundTaskKind.Limits ? 0.35 : 0.26;
            int col2W = Math.Max(UITheme.Scale(85, _currentDpiScale), (int)(totalW * col2Ratio));
            int col3W = Math.Max(UITheme.Scale(105, _currentDpiScale), (int)(totalW * col3Ratio));
            int col1W = Math.Max(UITheme.Scale(140, _currentDpiScale), totalW - col2W - col3W);

            _lvDetails.Columns[0].Width = col1W;
            _lvDetails.Columns[1].Width = col2W;
            _lvDetails.Columns[2].Width = col3W;
        }

        private void ToggleAllPauseClicked()
        {
            bool shouldPause = !_telegramService.AreAllPausableTasksPaused();
            _telegramService.SetAllBackgroundTasksPaused(shouldPause);
            _ = RefreshDataAsync();
        }

        private void ToggleSelectedTaskPauseClicked()
        {
            if (_selectedKind == BackgroundTaskKind.Limits) return;
            bool nextPaused = !_telegramService.IsTaskPaused(_selectedKind);
            _telegramService.SetTaskPaused(_selectedKind, nextPaused);
            _ = RefreshDataAsync();
        }

        private sealed class DetailRowModel
        {
            public string Key { get; init; } = string.Empty;
            public string Col1 { get; init; } = string.Empty;
            public string Col2 { get; init; } = string.Empty;
            public string Col3 { get; init; } = string.Empty;
            public Color ForeColor { get; init; } = UITheme.TextMain;
        }

        private async Task RefreshDataAsync()
        {
            if (IsDisposed || Disposing) return;
            if (Interlocked.CompareExchange(ref _isRefreshingFlag, 1, 0) != 0) return;

            var kindSnapshot = _selectedKind;
            try
            {
                var data = await Task.Run(() =>
                {
                    var snap = _telegramService.GetBackgroundTasksSnapshot();
                    var details = BuildDetailRows(kindSnapshot, snap);
                    return (snap, details);
                });

                if (IsDisposed || Disposing) return;

                if (InvokeRequired)
                {
                    BeginInvoke(new Action(() => ApplySnapshotToUi(kindSnapshot, data.snap, data.details)));
                }
                else
                {
                    ApplySnapshotToUi(kindSnapshot, data.snap, data.details);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("BackgroundTasksForm", $"Ошибка обновления списка фоновых задач: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _isRefreshingFlag, 0);
            }
        }

        private List<DetailRowModel> BuildDetailRows(BackgroundTaskKind kind, BackgroundTasksSnapshot snap)
        {
            var rows = new List<DetailRowModel>();
            bool isPaused = _telegramService.IsTaskPaused(kind);

            switch (kind)
            {
                case BackgroundTaskKind.Captions:
                {
                    var folders = _repository.GetPendingCaptionFolderSummaries();
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Caption);
                    for (int i = 0; i < folders.Count; i++)
                    {
                        var f = folders[i];
                        string status = isPaused
                            ? "На паузе"
                            : (flood != null
                                ? $"FLOOD_WAIT ({FormatDuration(flood.RemainingSeconds)})"
                                : (snap.IsCaptionCapPaused
                                    ? (snap.WriteWindowResetUtc.HasValue
                                        ? $"Резерв квоты до {snap.WriteWindowResetUtc.Value.ToLocalTime():HH:mm:ss}"
                                        : "Резерв квоты")
                                    : (i == 0 ? "В работе" : "Ожидает")));
                        rows.Add(new DetailRowModel
                        {
                            Key = f.GroupKey,
                            Col1 = f.DisplayName,
                            Col2 = f.ItemCount.ToString("N0", RuCulture),
                            Col3 = status,
                            ForeColor = isPaused
                                ? Color.FromArgb(180, 110, 10)
                                : ((flood != null || snap.IsCaptionCapPaused) ? Color.FromArgb(190, 115, 0) : UITheme.TextMain)
                        });
                    }
                    break;
                }
                case BackgroundTaskKind.VirtualForwards:
                {
                    var folders = _repository.GetPendingVirtualForwardFolderSummaries();
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Forward);
                    for (int i = 0; i < folders.Count; i++)
                    {
                        var f = folders[i];
                        string status = isPaused
                            ? "На паузе"
                            : (flood != null
                                ? (flood.IsUploadStopped ? $"Остановлено ({FormatDuration(flood.RemainingSeconds)})" : $"FLOOD_WAIT ({FormatDuration(flood.RemainingSeconds)})")
                                : (snap.IsForwardCapPaused
                                    ? (snap.ForwardWindowResetUtc.HasValue
                                        ? $"Потолок 1 920 до {snap.ForwardWindowResetUtc.Value.ToLocalTime():HH:mm:ss}"
                                        : "Потолок квоты")
                                    : (i == 0 ? "В работе" : "Ожидает")));
                        rows.Add(new DetailRowModel
                        {
                            Key = f.GroupKey,
                            Col1 = f.DisplayName,
                            Col2 = f.ItemCount.ToString("N0", RuCulture),
                            Col3 = status,
                            ForeColor = isPaused
                                ? Color.FromArgb(180, 110, 10)
                                : (flood != null
                                    ? (flood.IsUploadStopped ? UITheme.TextDanger : Color.FromArgb(190, 115, 0))
                                    : (snap.IsForwardCapPaused ? Color.FromArgb(190, 115, 0) : UITheme.TextMain))
                        });
                    }
                    break;
                }
                case BackgroundTaskKind.Deletions:
                {
                    var channels = _repository.GetPendingDeletionChannelSummaries();
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Background);
                    for (int i = 0; i < channels.Count; i++)
                    {
                        var ch = channels[i];
                        string status = isPaused
                            ? "На паузе"
                            : (flood != null
                                ? $"FLOOD_WAIT ({FormatDuration(flood.RemainingSeconds)})"
                                : (i == 0 ? "В работе" : "Ожидает"));
                        rows.Add(new DetailRowModel
                        {
                            Key = ch.GroupKey,
                            Col1 = ch.DisplayName,
                            Col2 = ch.ItemCount.ToString("N0", RuCulture),
                            Col3 = status,
                            ForeColor = isPaused
                                ? Color.FromArgb(180, 110, 10)
                                : (flood != null ? Color.FromArgb(190, 115, 0) : UITheme.TextMain)
                        });
                    }
                    break;
                }
                case BackgroundTaskKind.ChannelMigrations:
                {
                    var groups = _repository.GetPendingChannelMigrationFolderSummaries();
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Forward);
                    for (int i = 0; i < groups.Count; i++)
                    {
                        var g = groups[i];
                        string status = isPaused
                            ? "На паузе"
                            : (flood != null
                                ? $"FLOOD_WAIT ({FormatDuration(flood.RemainingSeconds)})"
                                : (snap.IsForwardCapPaused
                                    ? (snap.ForwardWindowResetUtc.HasValue
                                        ? $"Потолок 1 920 до {snap.ForwardWindowResetUtc.Value.ToLocalTime():HH:mm:ss}"
                                        : "Потолок квоты")
                                    : (i == 0 ? "В работе" : "Ожидает")));
                        rows.Add(new DetailRowModel
                        {
                            Key = g.GroupKey,
                            Col1 = g.DisplayName,
                            Col2 = g.ItemCount.ToString("N0", RuCulture),
                            Col3 = status,
                            ForeColor = isPaused
                                ? Color.FromArgb(180, 110, 10)
                                : ((flood != null || snap.IsForwardCapPaused) ? Color.FromArgb(190, 115, 0) : UITheme.TextMain)
                        });
                    }
                    break;
                }
                case BackgroundTaskKind.Uploads:
                {
                    for (int i = 0; i < snap.Uploads.Count; i++)
                    {
                        var u = snap.Uploads[i];
                        string display = string.IsNullOrWhiteSpace(u.FolderPath) || u.FolderPath == "/"
                            ? u.FileName
                            : $"{u.FileName}  ({u.FolderPath})";
                        string progress = FormatTransferProgress(u.TransferredBytes, u.TotalBytes);
                        string status = u.IsActive && u.BytesPerSecond > 0
                            ? $"{u.StatusText} • {FormatSpeed(u.BytesPerSecond)}"
                            : u.StatusText;

                        rows.Add(new DetailRowModel
                        {
                            Key = $"up:{i}:{u.FileName}",
                            Col1 = display,
                            Col2 = progress,
                            Col3 = status,
                            ForeColor = u.IsActive ? UITheme.TextSuccess : (isPaused ? Color.FromArgb(180, 110, 10) : UITheme.TextMain)
                        });
                    }
                    break;
                }
                case BackgroundTaskKind.Downloads:
                {
                    for (int i = 0; i < snap.Downloads.Count; i++)
                    {
                        var d = snap.Downloads[i];
                        string display = string.IsNullOrWhiteSpace(d.FolderPath) || d.FolderPath == "/"
                            ? d.FileName
                            : $"{d.FileName}  ({d.FolderPath})";
                        string progress = FormatTransferProgress(d.TransferredBytes, d.TotalBytes);
                        rows.Add(new DetailRowModel
                        {
                            Key = $"dl:{i}:{d.FileName}",
                            Col1 = display,
                            Col2 = progress,
                            Col3 = d.StatusText,
                            ForeColor = d.IsActive ? Color.FromArgb(20, 100, 185) : (isPaused ? Color.FromArgb(180, 110, 10) : UITheme.TextMain)
                        });
                    }
                    break;
                }
                case BackgroundTaskKind.Limits:
                {
                    foreach (var flood in snap.ActiveFloods)
                    {
                        string scopeName = flood.Scope switch
                        {
                            FloodWaitScope.Upload => flood.IsUploadStopped ? "FLOOD_WAIT (Остановка отправки)" : "FLOOD_WAIT (Отправка)",
                            FloodWaitScope.Download => "FLOOD_WAIT (Скачивание)",
                            FloodWaitScope.Caption => "FLOOD_WAIT (Подписи)",
                            FloodWaitScope.Forward => flood.IsUploadStopped ? "FLOOD_WAIT (Остановка пересылки)" : "FLOOD_WAIT (Пересылка)",
                            FloodWaitScope.Background => "FLOOD_WAIT (Фон / Удаление)",
                            _ => "FLOOD_WAIT (Общий)"
                        };
                        if (!string.IsNullOrWhiteSpace(flood.FileName))
                        {
                            scopeName += $" • {flood.FileName}";
                        }

                        rows.Add(new DetailRowModel
                        {
                            Key = $"flood:{flood.Scope}",
                            Col1 = scopeName,
                            Col2 = FormatDuration(flood.RemainingSeconds),
                            Col3 = flood.IsUploadStopped ? "Остановлено" : "Ожидание",
                            ForeColor = flood.IsUploadStopped ? UITheme.TextDanger : Color.FromArgb(190, 115, 0)
                        });
                    }

                    string FormatFixedWindowReset(DateTime? resetUtc)
                    {
                        if (!resetUtc.HasValue) return "окно не запущено";
                        int remSec = Math.Max(0, (int)Math.Ceiling((resetUtc.Value - DateTime.UtcNow).TotalSeconds));
                        string localTime = resetUtc.Value.ToLocalTime().ToString("HH:mm:ss");
                        return $"сброс в {localTime} (через {FormatDuration(remSec)})";
                    }

                    string writeResetHint = FormatFixedWindowReset(snap.WriteWindowResetUtc);
                    string writeStatus;
                    Color writeColor;
                    if (snap.IsWriteCapPaused)
                    {
                        writeStatus = $"Потолок 1 920 ({writeResetHint})";
                        writeColor = Color.FromArgb(190, 115, 0);
                    }
                    else if (snap.WriteDelayMs > 0)
                    {
                        writeStatus = $"Замедление {snap.WriteDelayMs / 1000.0:F1} с ({writeResetHint})";
                        writeColor = Color.FromArgb(190, 115, 0);
                    }
                    else if (snap.IsCaptionCapPaused)
                    {
                        writeStatus = $"Резерв подписей с 1 600 ({writeResetHint})";
                        writeColor = Color.FromArgb(190, 115, 0);
                    }
                    else
                    {
                        writeStatus = $"Норма ({writeResetHint})";
                        writeColor = UITheme.TextMain;
                    }

                    rows.Add(new DetailRowModel
                    {
                        Key = "rate:write",
                        Col1 = "Часовой лимит отправки и подписей (Send + Edit)",
                        Col2 = $"{snap.WriteHourlyCount.ToString("N0", RuCulture)} / {snap.WriteHourlyLimit.ToString("N0", RuCulture)}",
                        Col3 = writeStatus,
                        ForeColor = writeColor
                    });

                    string fwdResetHint = FormatFixedWindowReset(snap.ForwardWindowResetUtc);
                    string fwdStatus;
                    Color fwdColor;
                    if (snap.IsForwardCapPaused)
                    {
                        fwdStatus = $"Потолок 1 920 ({fwdResetHint})";
                        fwdColor = Color.FromArgb(190, 115, 0);
                    }
                    else if (snap.ForwardDelayMs > 0)
                    {
                        fwdStatus = $"Замедление {snap.ForwardDelayMs / 1000.0:F1} с ({fwdResetHint})";
                        fwdColor = Color.FromArgb(190, 115, 0);
                    }
                    else
                    {
                        fwdStatus = $"Норма ({fwdResetHint})";
                        fwdColor = UITheme.TextMain;
                    }

                    rows.Add(new DetailRowModel
                    {
                        Key = "rate:forward",
                        Col1 = "Часовой лимит межканальной пересылки (ForwardMessages)",
                        Col2 = $"{snap.ForwardHourlyCount.ToString("N0", RuCulture)} / {snap.ForwardHourlyLimit.ToString("N0", RuCulture)}",
                        Col3 = fwdStatus,
                        ForeColor = fwdColor
                    });
                    break;
                }
            }

            return rows;
        }

        private void ApplySnapshotToUi(BackgroundTaskKind renderedKind, BackgroundTasksSnapshot snap, List<DetailRowModel> details)
        {
            if (IsDisposed || Disposing) return;
            _lastSnapshot = snap;

            _lblTotalSummary.Text = $"Всего в работе: {snap.TotalActiveWorkCount.ToString("N0", RuCulture)}";
            _btnToggleAllPause.Text = snap.AreAllBackgroundPaused ? "Возобновить все" : "Пауза всех";

            // Обновление левой таблицы задач
            _lvTasks.BeginUpdate();
            try
            {
                for (int i = 0; i < _lvTasks.Items.Count; i++)
                {
                    var item = _lvTasks.Items[i];
                    if (item.Tag is not BackgroundTaskKind kind) continue;

                    (int count, string status, Color color) = GetTaskSummaryPresentation(kind, snap);
                    string countText = count.ToString("N0", RuCulture);

                    if (item.SubItems[1].Text != countText)
                    {
                        item.SubItems[1].Text = countText;
                    }
                    if (item.SubItems[2].Text != status)
                    {
                        item.SubItems[2].Text = status;
                    }
                    if (item.ForeColor != color)
                    {
                        item.ForeColor = color;
                    }
                    for (int sIdx = 0; sIdx < item.SubItems.Count; sIdx++)
                    {
                        if (item.SubItems[sIdx].ForeColor != color)
                        {
                            item.SubItems[sIdx].ForeColor = color;
                        }
                    }
                }
            }
            finally
            {
                _lvTasks.EndUpdate();
            }

            // Если пользователь успел кликнуть на другую задачу пока шёл фоновый запрос — не перезаписываем правую панель устаревшими данными
            if (renderedKind != _selectedKind)
            {
                return;
            }

            // Шапка правой панели
            UpdateRightHeaderPresentation(renderedKind, snap);

            // Правая таблица деталей
            ConfigureDetailColumns(renderedKind);

            _lvDetails.BeginUpdate();
            try
            {
                string? selectedKey = _lvDetails.SelectedItems.Count > 0
                    ? _lvDetails.SelectedItems[0].Tag as string
                    : null;

                bool canPatchInPlace = _lvDetails.Items.Count == details.Count;
                if (canPatchInPlace)
                {
                    for (int i = 0; i < details.Count; i++)
                    {
                        var existing = _lvDetails.Items[i];
                        var model = details[i];
                        if (!Equals(existing.Tag, model.Key))
                        {
                            canPatchInPlace = false;
                            break;
                        }
                    }
                }

                if (canPatchInPlace)
                {
                    for (int i = 0; i < details.Count; i++)
                    {
                        var existing = _lvDetails.Items[i];
                        var model = details[i];
                        if (existing.Text != model.Col1) existing.Text = model.Col1;
                        if (existing.SubItems[1].Text != model.Col2) existing.SubItems[1].Text = model.Col2;
                        if (existing.SubItems[2].Text != model.Col3) existing.SubItems[2].Text = model.Col3;
                        if (existing.ForeColor != model.ForeColor) existing.ForeColor = model.ForeColor;
                        for (int sIdx = 0; sIdx < existing.SubItems.Count; sIdx++)
                        {
                            if (existing.SubItems[sIdx].ForeColor != model.ForeColor)
                            {
                                existing.SubItems[sIdx].ForeColor = model.ForeColor;
                            }
                        }
                    }
                }
                else
                {
                    _lvDetails.Items.Clear();
                    foreach (var model in details)
                    {
                        var item = new ListViewItem(model.Col1)
                        {
                            Tag = model.Key,
                            ForeColor = model.ForeColor,
                            UseItemStyleForSubItems = false
                        };
                        var sub2 = item.SubItems.Add(model.Col2);
                        sub2.ForeColor = model.ForeColor;
                        var sub3 = item.SubItems.Add(model.Col3);
                        sub3.ForeColor = model.ForeColor;
                        if (selectedKey != null && model.Key == selectedKey)
                        {
                            item.Selected = true;
                        }
                        _lvDetails.Items.Add(item);
                    }
                }
            }
            finally
            {
                _lvDetails.EndUpdate();
            }

            _lblEmptyDetails.Visible = details.Count == 0;
        }

        private void UpdateRightHeaderPresentation(BackgroundTaskKind kind, BackgroundTasksSnapshot snap)
        {
            string title = TaskDescriptors.FirstOrDefault(d => d.Kind == kind)?.Title ?? "Задача";
            (int count, string status, Color _) = GetTaskSummaryPresentation(kind, snap);

            _lblTaskTitle.Text = kind == BackgroundTaskKind.Limits
                ? title
                : $"{title} ({count.ToString("N0", RuCulture)})";

            if (kind == BackgroundTaskKind.Limits)
            {
                _btnTaskPause.Visible = false;
                _lblTaskState.Text = snap.ActiveFloodsCount > 0
                    ? $"Активных ограничений FLOOD_WAIT: {snap.ActiveFloodsCount}"
                    : "Активных пауз FLOOD_WAIT нет, показаны текущие часовые лимиты";
                _lblTaskState.ForeColor = snap.ActiveFloodsCount > 0 ? Color.FromArgb(190, 115, 0) : UITheme.TextMuted;
            }
            else
            {
                _btnTaskPause.Visible = true;
                bool isPaused = _telegramService.IsTaskPaused(kind);
                _btnTaskPause.Text = isPaused ? "Возобновить" : "Пауза";

                string stateLine = $"Состояние: {status}";
                if (kind == BackgroundTaskKind.Captions && !isPaused && snap.CaptionsCount > 0)
                {
                    if (snap.IsCaptionCapPaused)
                    {
                        stateLine += snap.WriteWindowResetUtc.HasValue
                            ? $" • резерв квоты под отправку до {snap.WriteWindowResetUtc.Value.ToLocalTime():HH:mm:ss}"
                            : " • резерв квоты под отправку";
                    }
                    else if (snap.WriteDelayMs > 0)
                    {
                        stateLine += $" • задержка лимита {snap.WriteDelayMs / 1000.0:F1} сек/запрос";
                    }
                }
                else if ((kind == BackgroundTaskKind.VirtualForwards || kind == BackgroundTaskKind.ChannelMigrations) && !isPaused &&
                         ((kind == BackgroundTaskKind.VirtualForwards && snap.VirtualForwardsCount > 0) ||
                          (kind == BackgroundTaskKind.ChannelMigrations && snap.ChannelMigrationsCount > 0)))
                {
                    if (snap.IsForwardCapPaused)
                    {
                        stateLine += snap.ForwardWindowResetUtc.HasValue
                            ? $" • потолок 1 920 до {snap.ForwardWindowResetUtc.Value.ToLocalTime():HH:mm:ss}"
                            : " • потолок 1 920";
                    }
                    else if (snap.ForwardDelayMs > 0)
                    {
                        stateLine += $" • замедление пересылки {snap.ForwardDelayMs / 1000.0:F1} сек";
                    }
                }
                else if (kind == BackgroundTaskKind.Uploads && !isPaused)
                {
                    if (snap.IsWriteCapPaused)
                    {
                        stateLine += snap.WriteWindowResetUtc.HasValue
                            ? $" • потолок 1 920, ждём сброса до {snap.WriteWindowResetUtc.Value.ToLocalTime():HH:mm:ss}"
                            : " • потолок 1 920, ожидание сброса";
                    }
                    else if (snap.WriteDelayMs > 0)
                    {
                        stateLine += $" • превентивное замедление {snap.WriteDelayMs / 1000.0:F1} сек";
                    }
                }

                _lblTaskState.Text = stateLine;
                _lblTaskState.ForeColor = isPaused ? Color.FromArgb(180, 110, 10) : UITheme.TextMuted;
            }

            UpdateRightHeaderWrapWidth();
        }

        private static (int Count, string Status, Color Color) GetTaskSummaryPresentation(BackgroundTaskKind kind, BackgroundTasksSnapshot snap)
        {
            switch (kind)
            {
                case BackgroundTaskKind.Captions:
                {
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Caption);
                    if (snap.IsCaptionsPaused) return (snap.CaptionsCount, "На паузе", Color.FromArgb(180, 110, 10));
                    if (flood != null) return (snap.CaptionsCount, $"FLOOD {FormatDuration(flood.RemainingSeconds)}", Color.FromArgb(190, 115, 0));
                    if (snap.CaptionsCount > 0)
                    {
                        if (snap.IsCaptionCapPaused) return (snap.CaptionsCount, "Резерв квоты", Color.FromArgb(190, 115, 0));
                        return (snap.CaptionsCount, snap.WriteDelayMs > 0 ? "Замедлено" : "Активно", snap.WriteDelayMs > 0 ? Color.FromArgb(190, 115, 0) : UITheme.TextMain);
                    }
                    return (0, "Пусто", UITheme.TextMuted);
                }
                case BackgroundTaskKind.VirtualForwards:
                {
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Forward);
                    if (snap.IsVirtualForwardsPaused) return (snap.VirtualForwardsCount, "На паузе", Color.FromArgb(180, 110, 10));
                    if (flood != null) return (snap.VirtualForwardsCount, $"FLOOD {FormatDuration(flood.RemainingSeconds)}", flood.IsUploadStopped ? UITheme.TextDanger : Color.FromArgb(190, 115, 0));
                    if (snap.VirtualForwardsCount > 0)
                    {
                        if (snap.IsForwardCapPaused) return (snap.VirtualForwardsCount, "Потолок квоты", Color.FromArgb(190, 115, 0));
                        return (snap.VirtualForwardsCount, snap.ForwardDelayMs > 0 ? "Замедлено" : "Активно", snap.ForwardDelayMs > 0 ? Color.FromArgb(190, 115, 0) : UITheme.TextMain);
                    }
                    return (0, "Пусто", UITheme.TextMuted);
                }
                case BackgroundTaskKind.Deletions:
                {
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Background);
                    if (snap.IsDeletionsPaused) return (snap.DeletionsCount, "На паузе", Color.FromArgb(180, 110, 10));
                    if (flood != null && snap.DeletionsCount > 0) return (snap.DeletionsCount, $"FLOOD {FormatDuration(flood.RemainingSeconds)}", Color.FromArgb(190, 115, 0));
                    if (snap.DeletionsCount > 0) return (snap.DeletionsCount, "Активно", UITheme.TextMain);
                    return (0, "Пусто", UITheme.TextMuted);
                }
                case BackgroundTaskKind.ChannelMigrations:
                {
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Forward);
                    if (snap.IsChannelMigrationsPaused) return (snap.ChannelMigrationsCount, "На паузе", Color.FromArgb(180, 110, 10));
                    if (flood != null) return (snap.ChannelMigrationsCount, $"FLOOD {FormatDuration(flood.RemainingSeconds)}", flood.IsUploadStopped ? UITheme.TextDanger : Color.FromArgb(190, 115, 0));
                    if (snap.ChannelMigrationsCount > 0)
                    {
                        if (snap.IsForwardCapPaused) return (snap.ChannelMigrationsCount, "Потолок квоты", Color.FromArgb(190, 115, 0));
                        return (snap.ChannelMigrationsCount, snap.ForwardDelayMs > 0 ? "Замедлено" : "Активно", snap.ForwardDelayMs > 0 ? Color.FromArgb(190, 115, 0) : UITheme.TextMain);
                    }
                    return (0, "Пусто", UITheme.TextMuted);
                }
                case BackgroundTaskKind.Uploads:
                {
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Upload);
                    if (snap.IsUploadsPaused) return (snap.UploadsCount, "На паузе", Color.FromArgb(180, 110, 10));
                    if (flood != null) return (snap.UploadsCount, $"FLOOD {FormatDuration(flood.RemainingSeconds)}", flood.IsUploadStopped ? UITheme.TextDanger : Color.FromArgb(190, 115, 0));
                    if (snap.UploadsCount > 0)
                    {
                        if (snap.IsWriteCapPaused) return (snap.UploadsCount, "Потолок квоты", Color.FromArgb(190, 115, 0));
                        return (snap.UploadsCount, "Передача", UITheme.TextSuccess);
                    }
                    return (0, "Пусто", UITheme.TextMuted);
                }
                case BackgroundTaskKind.Downloads:
                {
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Download);
                    if (snap.IsDownloadsPaused) return (snap.DownloadsCount, "На паузе", Color.FromArgb(180, 110, 10));
                    if (flood != null) return (snap.DownloadsCount, $"FLOOD {FormatDuration(flood.RemainingSeconds)}", Color.FromArgb(190, 115, 0));
                    if (snap.DownloadsCount > 0) return (snap.DownloadsCount, "Передача", Color.FromArgb(20, 100, 185));
                    return (0, "Пусто", UITheme.TextMuted);
                }
                case BackgroundTaskKind.Limits:
                default:
                {
                    if (snap.ActiveFloodsCount > 0)
                    {
                        bool hasStop = snap.ActiveFloods.Any(f => f.IsUploadStopped);
                        return (snap.ActiveFloodsCount, "FLOOD_WAIT", hasStop ? UITheme.TextDanger : Color.FromArgb(190, 115, 0));
                    }
                    if (snap.IsWriteCapPaused || snap.IsForwardCapPaused)
                    {
                        return (0, "Потолок квоты", Color.FromArgb(190, 115, 0));
                    }
                    if (snap.WriteDelayMs > 0 || snap.ForwardDelayMs > 0 || snap.IsCaptionCapPaused)
                    {
                        return (0, "Замедление", Color.FromArgb(190, 115, 0));
                    }
                    return (0, "Норма", UITheme.TextMuted);
                }
            }
        }

        private static string FormatDuration(int totalSeconds)
        {
            int sec = Math.Max(0, totalSeconds);
            var ts = TimeSpan.FromSeconds(sec);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }

        private static string FormatTransferProgress(long transferred, long total)
        {
            if (total <= 0)
            {
                return transferred > 0 ? FormatBytes(transferred) : "—";
            }
            double pct = Math.Clamp((double)transferred * 100.0 / total, 0.0, 100.0);
            return $"{pct:F0}% ({FormatBytes(transferred)} / {FormatBytes(total)})";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} Б";
            if (bytes < 1048576) return $"{bytes / 1024.0:F1} КБ";
            if (bytes < 1073741824) return $"{bytes / 1048576.0:F1} МБ";
            return $"{bytes / 1073741824.0:F2} ГБ";
        }

        private static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec <= 0) return string.Empty;
            if (bytesPerSec < 1024) return $"{bytesPerSec:F0} Б/с";
            if (bytesPerSec < 1048576) return $"{bytesPerSec / 1024.0:F1} КБ/с";
            return $"{bytesPerSec / 1048576.0:F1} МБ/с";
        }

        private sealed class DoubleBufferedListView : ListView
        {
            public DoubleBufferedListView()
            {
                DoubleBuffered = true;
            }
        }
    }
}
