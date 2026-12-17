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

        private const int BaseClientWidth = 1020;
        private const int BaseClientHeight = 540;
        private const int BaseMinWidth = 760;
        private const int BaseMinHeight = 420;
        private const int BaseLeftPanelWidth = 360;
        private const int BaseLeftPanelMin = 290;
        private const int BaseRightPanelMin = 380;

        private enum DetailColumnLayoutKind
        {
            Folders = 0,
            Deletions = 1,
            Transfers = 2,
            Limits = 3
        }

        private sealed class SessionLayoutState
        {
            public int? ClientWidth96;
            public int? ClientHeight96;
            public bool IsMaximized;
            public int? SplitterDistance96;
            public int[]? TasksColumns96;
            public int TasksTotalWidth96;
            public readonly Dictionary<DetailColumnLayoutKind, (int[] Cols96, int TotalWidth96)> DetailColumns96 = new();
        }

        private static readonly SessionLayoutState _sessionLayout = new();

        private readonly List<Action<float>> _dpiScalers = new();
        private float _currentDpiScale = 1.0f;
        private bool _isLayoutInitialized = false;
        private bool _isApplyingLayout = false;
        private bool _isApplyingColumnWidths = false;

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
            new() { Kind = BackgroundTaskKind.Uploads, Title = "Отправка" },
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

        private int UnscaleTo96(int pxActual)
        {
            float safeScale = _currentDpiScale > 0.1f ? _currentDpiScale : 1.0f;
            return Math.Max(1, (int)Math.Round(pxActual / safeScale));
        }

        private static DetailColumnLayoutKind GetDetailLayoutKind(BackgroundTaskKind kind)
        {
            return kind switch
            {
                BackgroundTaskKind.Deletions => DetailColumnLayoutKind.Deletions,
                BackgroundTaskKind.Uploads or BackgroundTaskKind.Downloads => DetailColumnLayoutKind.Transfers,
                BackgroundTaskKind.Limits => DetailColumnLayoutKind.Limits,
                _ => DetailColumnLayoutKind.Folders
            };
        }

        private void UpdateFormClientSize(float dpiScale)
        {
            int desiredW96 = _sessionLayout.ClientWidth96 ?? BaseClientWidth;
            int desiredH96 = _sessionLayout.ClientHeight96 ?? BaseClientHeight;
            int targetW = UITheme.Scale(desiredW96, dpiScale);
            int targetH = UITheme.Scale(desiredH96, dpiScale);

            Rectangle workingArea = IsHandleCreated
                ? Screen.FromHandle(Handle).WorkingArea
                : Screen.FromPoint(Cursor.Position).WorkingArea;

            Size nonClient = Size - ClientSize;
            int maxW = Math.Max(540, workingArea.Width - Math.Max(0, nonClient.Width));
            int maxH = Math.Max(360, workingArea.Height - Math.Max(0, nonClient.Height));

            MinimumSize = new Size(
                Math.Min(UITheme.Scale(BaseMinWidth, dpiScale), maxW),
                Math.Min(UITheme.Scale(BaseMinHeight, dpiScale), maxH));

            if (WindowState == FormWindowState.Normal)
            {
                ClientSize = new Size(Math.Min(targetW, maxW), Math.Min(targetH, maxH));
            }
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

            int desiredDist96 = _sessionLayout.SplitterDistance96 ?? BaseLeftPanelWidth;
            int desiredDist = UITheme.Scale(desiredDist96, dpiScale);
            int minAllowed = _split.Panel1MinSize;
            int maxAllowed = Math.Max(minAllowed, totalW - _split.Panel2MinSize);
            _split.SplitterDistance = Math.Clamp(desiredDist, minAllowed, maxAllowed);
        }

        private void ApplyDpiScale(float dpiScale)
        {
            if (dpiScale <= 0f) dpiScale = 1.0f;
            _currentDpiScale = dpiScale;

            _isApplyingLayout = true;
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
                _isApplyingLayout = false;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            _isApplyingLayout = true;
            try
            {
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

                if (_sessionLayout.IsMaximized)
                {
                    WindowState = FormWindowState.Maximized;
                }
            }
            finally
            {
                _isApplyingLayout = false;
            }

            _ = RefreshDataAsync();
            _refreshTimer.Start();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _isApplyingLayout = true;
            try
            {
                UpdateSplitMetrics(_currentDpiScale);
                ResizeTasksColumns();
                ResizeDetailsColumns();
                UpdateRightHeaderWrapWidth();
            }
            finally
            {
                _isApplyingLayout = false;
                _isLayoutInitialized = true;
            }
            _refreshTimer.Start();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (!_isLayoutInitialized || _isApplyingLayout) return;

            _sessionLayout.IsMaximized = WindowState == FormWindowState.Maximized;
            if (WindowState == FormWindowState.Normal)
            {
                _sessionLayout.ClientWidth96 = UnscaleTo96(ClientSize.Width);
                _sessionLayout.ClientHeight96 = UnscaleTo96(ClientSize.Height);
            }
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
            if (_isLayoutInitialized)
            {
                _sessionLayout.IsMaximized = WindowState == FormWindowState.Maximized;
                if (WindowState == FormWindowState.Normal)
                {
                    _sessionLayout.ClientWidth96 = UnscaleTo96(ClientSize.Width);
                    _sessionLayout.ClientHeight96 = UnscaleTo96(ClientSize.Height);
                }
                if (_split != null && !_split.IsDisposed && _split.Width > 0)
                {
                    _sessionLayout.SplitterDistance96 = UnscaleTo96(_split.SplitterDistance);
                }
            }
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
            _split.SplitterMoved += (s, e) =>
            {
                if (!_isLayoutInitialized || _isApplyingLayout) return;
                _sessionLayout.SplitterDistance96 = UnscaleTo96(_split.SplitterDistance);
                ResizeTasksColumns();
                ResizeDetailsColumns();
                UpdateRightHeaderWrapWidth();
            };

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
            _lvTasks.ColumnWidthChanged += (s, e) =>
            {
                if (!_isLayoutInitialized || _isApplyingLayout || _isApplyingColumnWidths || _lvTasks.Columns.Count < 3) return;
                int totalW = Math.Max(140, _lvTasks.ClientSize.Width - 4);
                _sessionLayout.TasksColumns96 = new[]
                {
                    UnscaleTo96(_lvTasks.Columns[0].Width),
                    UnscaleTo96(_lvTasks.Columns[1].Width),
                    UnscaleTo96(_lvTasks.Columns[2].Width)
                };
                _sessionLayout.TasksTotalWidth96 = UnscaleTo96(totalW);
            };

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
            _lvDetails.ColumnWidthChanged += (s, e) =>
            {
                if (!_isLayoutInitialized || _isApplyingLayout || _isApplyingColumnWidths || _lvDetails.Columns.Count < 3) return;
                var layoutKind = GetDetailLayoutKind(_lastRenderedDetailsKind ?? _selectedKind);
                int totalW = Math.Max(200, _lvDetails.ClientSize.Width - 4);
                _sessionLayout.DetailColumns96[layoutKind] = (new[]
                {
                    UnscaleTo96(_lvDetails.Columns[0].Width),
                    UnscaleTo96(_lvDetails.Columns[1].Width),
                    UnscaleTo96(_lvDetails.Columns[2].Width)
                }, UnscaleTo96(totalW));
            };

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
            int totalW = Math.Max(140, _lvTasks.ClientSize.Width - 4);

            int titleW;
            int countW;
            int statusW;
            if (_sessionLayout.TasksColumns96 is { Length: 3 } savedCols && _sessionLayout.TasksTotalWidth96 > 0)
            {
                countW = Math.Max(UITheme.Scale(40, _currentDpiScale), UITheme.Scale(savedCols[1], _currentDpiScale));
                statusW = Math.Max(UITheme.Scale(60, _currentDpiScale), UITheme.Scale(savedCols[2], _currentDpiScale));
                int savedCol0 = UITheme.Scale(savedCols[0], _currentDpiScale);
                int savedTotal = UITheme.Scale(_sessionLayout.TasksTotalWidth96, _currentDpiScale);
                int delta = totalW - savedTotal;
                titleW = Math.Max(UITheme.Scale(80, _currentDpiScale), savedCol0 + delta);
            }
            else
            {
                countW = Math.Clamp((int)(totalW * 0.17), UITheme.Scale(54, _currentDpiScale), UITheme.Scale(74, _currentDpiScale));
                statusW = Math.Clamp((int)(totalW * 0.36), UITheme.Scale(118, _currentDpiScale), UITheme.Scale(142, _currentDpiScale));
                titleW = Math.Max(UITheme.Scale(140, _currentDpiScale), totalW - countW - statusW);
            }

            _isApplyingColumnWidths = true;
            try
            {
                _lvTasks.Columns[0].Width = titleW;
                _lvTasks.Columns[1].Width = countW;
                _lvTasks.Columns[2].Width = statusW;
            }
            finally
            {
                _isApplyingColumnWidths = false;
            }
        }

        private void ConfigureDetailColumns(BackgroundTaskKind kind)
        {
            if (_lastRenderedDetailsKind == kind && _lvDetails.Columns.Count == 3)
            {
                return;
            }
            _lastRenderedDetailsKind = kind;

            _isApplyingColumnWidths = true;
            _lvDetails.BeginUpdate();
            try
            {
                _lvDetails.Items.Clear();
                _lvDetails.Columns.Clear();

                switch (kind)
                {
                    case BackgroundTaskKind.Deletions:
                        _lvDetails.Columns.Add("Канал хранилища", 320);
                        _lvDetails.Columns.Add("Сообщений", 90, HorizontalAlignment.Right);
                        _lvDetails.Columns.Add("Статус", 160);
                        break;
                    case BackgroundTaskKind.Uploads:
                    case BackgroundTaskKind.Downloads:
                        _lvDetails.Columns.Add("Файл и папка", 300);
                        _lvDetails.Columns.Add("Прогресс", 150, HorizontalAlignment.Right);
                        _lvDetails.Columns.Add("Статус", 160);
                        break;
                    case BackgroundTaskKind.Limits:
                        _lvDetails.Columns.Add("Контур / Ограничение", 250);
                        _lvDetails.Columns.Add("Значение", 115, HorizontalAlignment.Right);
                        _lvDetails.Columns.Add("Статус", 265);
                        break;
                    default:
                        _lvDetails.Columns.Add("Папка", 360);
                        _lvDetails.Columns.Add("Файлов", 80, HorizontalAlignment.Right);
                        _lvDetails.Columns.Add("Статус", 175);
                        break;
                }
            }
            finally
            {
                _lvDetails.EndUpdate();
                _isApplyingColumnWidths = false;
            }

            ResizeDetailsColumns();
        }

        private void ResizeDetailsColumns()
        {
            if (_lvDetails == null || _lvDetails.Columns.Count < 3 || _lvDetails.ClientSize.Width <= 20) return;
            var layoutKind = GetDetailLayoutKind(_lastRenderedDetailsKind ?? _selectedKind);
            int totalW = Math.Max(200, _lvDetails.ClientSize.Width - 4);

            int col1W;
            int col2W;
            int col3W;
            if (_sessionLayout.DetailColumns96.TryGetValue(layoutKind, out var saved) &&
                saved.Cols96.Length == 3 &&
                saved.TotalWidth96 > 0)
            {
                col2W = Math.Max(UITheme.Scale(45, _currentDpiScale), UITheme.Scale(saved.Cols96[1], _currentDpiScale));
                col3W = Math.Max(UITheme.Scale(70, _currentDpiScale), UITheme.Scale(saved.Cols96[2], _currentDpiScale));
                int savedCol0 = UITheme.Scale(saved.Cols96[0], _currentDpiScale);
                int savedTotal = UITheme.Scale(saved.TotalWidth96, _currentDpiScale);
                int delta = totalW - savedTotal;
                col1W = Math.Max(UITheme.Scale(100, _currentDpiScale), savedCol0 + delta);
            }
            else
            {
                switch (layoutKind)
                {
                    case DetailColumnLayoutKind.Limits:
                        col2W = Math.Clamp((int)(totalW * 0.17), UITheme.Scale(100, _currentDpiScale), UITheme.Scale(132, _currentDpiScale));
                        col3W = Math.Clamp((int)(totalW * 0.44), UITheme.Scale(275, _currentDpiScale), UITheme.Scale(325, _currentDpiScale));
                        break;
                    case DetailColumnLayoutKind.Transfers:
                        col2W = Math.Clamp((int)(totalW * 0.26), UITheme.Scale(135, _currentDpiScale), UITheme.Scale(185, _currentDpiScale));
                        col3W = Math.Clamp((int)(totalW * 0.26), UITheme.Scale(135, _currentDpiScale), UITheme.Scale(210, _currentDpiScale));
                        break;
                    case DetailColumnLayoutKind.Deletions:
                        col2W = Math.Clamp((int)(totalW * 0.15), UITheme.Scale(82, _currentDpiScale), UITheme.Scale(110, _currentDpiScale));
                        col3W = Math.Clamp((int)(totalW * 0.28), UITheme.Scale(145, _currentDpiScale), UITheme.Scale(185, _currentDpiScale));
                        break;
                    case DetailColumnLayoutKind.Folders:
                    default:
                        col2W = Math.Clamp((int)(totalW * 0.13), UITheme.Scale(68, _currentDpiScale), UITheme.Scale(90, _currentDpiScale));
                        col3W = Math.Clamp((int)(totalW * 0.28), UITheme.Scale(165, _currentDpiScale), UITheme.Scale(195, _currentDpiScale));
                        break;
                }
                col1W = Math.Max(UITheme.Scale(160, _currentDpiScale), totalW - col2W - col3W);
            }

            _isApplyingColumnWidths = true;
            try
            {
                _lvDetails.Columns[0].Width = col1W;
                _lvDetails.Columns[1].Width = col2W;
                _lvDetails.Columns[2].Width = col3W;
            }
            finally
            {
                _isApplyingColumnWidths = false;
            }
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
                                ? $"{FormatFloodCode(flood)} ({FormatDuration(flood.RemainingSeconds)})"
                                : (snap.IsCaptionCapPaused
                                    ? (snap.WriteWindowResetUtc.HasValue
                                        ? $"Резерв квоты до {snap.WriteWindowResetUtc.Value.ToLocalTime():HH:mm:ss}"
                                        : "Резерв квоты")
                                    : (snap.IsCaptionsYieldingToUploads
                                        ? "Ожидает отправку"
                                        : (i == 0 ? "В работе" : "Ожидает"))));
                        rows.Add(new DetailRowModel
                        {
                            Key = f.GroupKey,
                            Col1 = f.DisplayName,
                            Col2 = f.ItemCount.ToString("N0", RuCulture),
                            Col3 = status,
                            ForeColor = isPaused
                                ? Color.FromArgb(180, 110, 10)
                                : ((flood != null || snap.IsCaptionCapPaused || snap.IsCaptionsYieldingToUploads) ? Color.FromArgb(190, 115, 0) : UITheme.TextMain)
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
                                ? (flood.IsUploadStopped ? $"Остановлено ({FormatDuration(flood.RemainingSeconds)})" : $"{FormatFloodCode(flood)} ({FormatDuration(flood.RemainingSeconds)})")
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
                                ? $"{FormatFloodCode(flood)} ({FormatDuration(flood.RemainingSeconds)})"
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
                                ? $"{FormatFloodCode(flood)} ({FormatDuration(flood.RemainingSeconds)})"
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
                        string floodCode = FormatFloodCode(flood);
                        string scopeName = flood.Scope switch
                        {
                            FloodWaitScope.Upload => flood.IsUploadStopped ? $"{floodCode} (Остановка отправки)" : $"{floodCode} (Отправка)",
                            FloodWaitScope.Download => $"{floodCode} (Скачивание)",
                            FloodWaitScope.Caption => $"{floodCode} (Подписи)",
                            FloodWaitScope.Forward => flood.IsUploadStopped ? $"{floodCode} (Остановка пересылки)" : $"{floodCode} (Пересылка)",
                            FloodWaitScope.Background => $"{floodCode} (Фон / Удаление)",
                            _ => $"{floodCode} (Общий)"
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
                        writeStatus = $"Потолок 1 920 • {writeResetHint}";
                        writeColor = Color.FromArgb(190, 115, 0);
                    }
                    else if (snap.WriteDelayMs > 0)
                    {
                        writeStatus = $"Замедление {snap.WriteDelayMs / 1000.0:F1} с • {writeResetHint}";
                        writeColor = Color.FromArgb(190, 115, 0);
                    }
                    else if (snap.IsCaptionCapPaused)
                    {
                        writeStatus = $"Резерв 1 600 • {writeResetHint}";
                        writeColor = Color.FromArgb(190, 115, 0);
                    }
                    else
                    {
                        writeStatus = snap.WriteWindowResetUtc.HasValue
                            ? $"Норма • {writeResetHint}"
                            : "Норма (окно не запущено)";
                        writeColor = UITheme.TextMain;
                    }

                    rows.Add(new DetailRowModel
                    {
                        Key = "rate:write",
                        Col1 = "Лимит отправки и подписей (Send + Edit)",
                        Col2 = $"{snap.WriteHourlyCount.ToString("N0", RuCulture)} / {snap.WriteHourlyLimit.ToString("N0", RuCulture)}",
                        Col3 = writeStatus,
                        ForeColor = writeColor
                    });

                    int writeTotal = snap.WriteHourlyCount;
                    int sendPct = writeTotal > 0
                        ? (int)Math.Round(snap.WriteSendCount * 100.0 / writeTotal)
                        : 0;
                    int editPct = writeTotal > 0
                        ? Math.Max(0, 100 - sendPct)
                        : 0;

                    rows.Add(new DetailRowModel
                    {
                        Key = "rate:write:send",
                        Col1 = "  ├─ Отправка файлов (Send)",
                        Col2 = snap.WriteSendCount.ToString("N0", RuCulture),
                        Col3 = writeTotal > 0 ? $"файлы и бэкапы ({sendPct}% от расхода)" : "файлы и бэкапы",
                        ForeColor = UITheme.TextMuted
                    });

                    string editNote = snap.IsCaptionCapPaused ? "резерв с 1 600 • пауза" : "резерв с 1 600";
                    rows.Add(new DetailRowModel
                    {
                        Key = "rate:write:edit",
                        Col1 = "  └─ Обновление подписей (Edit)",
                        Col2 = snap.WriteCaptionCount.ToString("N0", RuCulture),
                        Col3 = writeTotal > 0 ? $"{editNote} ({editPct}% от расхода)" : editNote,
                        ForeColor = snap.IsCaptionCapPaused ? Color.FromArgb(190, 115, 0) : UITheme.TextMuted
                    });

                    string fwdResetHint = FormatFixedWindowReset(snap.ForwardWindowResetUtc);
                    string fwdStatus;
                    Color fwdColor;
                    if (snap.IsForwardCapPaused)
                    {
                        fwdStatus = $"Потолок 1 920 • {fwdResetHint}";
                        fwdColor = Color.FromArgb(190, 115, 0);
                    }
                    else if (snap.ForwardDelayMs > 0)
                    {
                        fwdStatus = $"Замедление {snap.ForwardDelayMs / 1000.0:F1} с • {fwdResetHint}";
                        fwdColor = Color.FromArgb(190, 115, 0);
                    }
                    else
                    {
                        fwdStatus = snap.ForwardWindowResetUtc.HasValue
                            ? $"Норма • {fwdResetHint}"
                            : "Норма (окно не запущено)";
                        fwdColor = UITheme.TextMain;
                    }

                    rows.Add(new DetailRowModel
                    {
                        Key = "rate:forward",
                        Col1 = "Лимит межканальной пересылки (Forward)",
                        Col2 = $"{snap.ForwardHourlyCount.ToString("N0", RuCulture)} / {snap.ForwardHourlyLimit.ToString("N0", RuCulture)}",
                        Col3 = fwdStatus,
                        ForeColor = fwdColor
                    });

                    string deleteStatus = snap.DeleteWindowResetUtc.HasValue
                        ? $"без лимита • {FormatFixedWindowReset(snap.DeleteWindowResetUtc)}"
                        : "без лимита (окно не запущено)";

                    rows.Add(new DetailRowModel
                    {
                        Key = "rate:delete",
                        Col1 = "Удаление сообщений (RPC / шт.)",
                        Col2 = $"{snap.DeleteRpcCount.ToString("N0", RuCulture)} ({snap.DeleteMessageCount.ToString("N0", RuCulture)})",
                        Col3 = deleteStatus,
                        ForeColor = UITheme.TextMain
                    });

                    string downloadStatus = snap.DownloadWindowResetUtc.HasValue
                        ? $"без лимита • {FormatFixedWindowReset(snap.DownloadWindowResetUtc)}"
                        : "без лимита (окно не запущено)";

                    rows.Add(new DetailRowModel
                    {
                        Key = "rate:download",
                        Col1 = "Скачивание (чанков)",
                        Col2 = snap.DownloadChunkCount.ToString("N0", RuCulture),
                        Col3 = downloadStatus,
                        ForeColor = UITheme.TextMain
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
                if (snap.ActiveFloodsCount > 0)
                {
                    bool allPremium = snap.ActiveFloods.All(f => f.IsPremiumWait);
                    bool anyPremium = snap.ActiveFloods.Any(f => f.IsPremiumWait);
                    string floodLabel = allPremium
                        ? "FLOOD_PREMIUM_WAIT"
                        : (anyPremium ? "FLOOD_WAIT / FLOOD_PREMIUM_WAIT" : "FLOOD_WAIT");
                    _lblTaskState.Text = $"Активных ограничений {floodLabel}: {snap.ActiveFloodsCount}";
                    _lblTaskState.ForeColor = Color.FromArgb(190, 115, 0);
                }
                else if (snap.IsWriteCapPaused || snap.IsForwardCapPaused)
                {
                    _lblTaskState.Text = "Активных пауз FLOOD_WAIT нет • действует превентивный потолок квоты";
                    _lblTaskState.ForeColor = Color.FromArgb(190, 115, 0);
                }
                else
                {
                    _lblTaskState.Text = "Активных пауз FLOOD_WAIT нет, показаны текущие часовые лимиты";
                    _lblTaskState.ForeColor = UITheme.TextMuted;
                }
            }
            else
            {
                _btnTaskPause.Visible = true;
                bool isPaused = _telegramService.IsTaskPaused(kind);
                _btnTaskPause.Text = isPaused ? "Возобновить" : "Пауза";

                static string FormatHeaderResetSuffix(DateTime? resetUtc)
                {
                    if (!resetUtc.HasValue) return string.Empty;
                    int remSec = Math.Max(0, (int)Math.Ceiling((resetUtc.Value - DateTime.UtcNow).TotalSeconds));
                    return $" • сброс в {resetUtc.Value.ToLocalTime():HH:mm:ss} (через {FormatDuration(remSec)})";
                }

                string stateLine = $"Состояние: {status}";
                if (kind == BackgroundTaskKind.Captions && !isPaused && snap.CaptionsCount > 0)
                {
                    if (snap.IsCaptionCapPaused)
                    {
                        stateLine = $"Состояние: Резерв квоты (1 600){FormatHeaderResetSuffix(snap.WriteWindowResetUtc)}";
                    }
                    else if (snap.IsCaptionsYieldingToUploads)
                    {
                        stateLine = "Состояние: Ожидает завершения активной отправки файлов";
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
                        stateLine = $"Состояние: Потолок квоты (1 920){FormatHeaderResetSuffix(snap.ForwardWindowResetUtc)}";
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
                        stateLine = $"Состояние: Потолок квоты (1 920){FormatHeaderResetSuffix(snap.WriteWindowResetUtc)}";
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
                    if (flood != null) return (snap.CaptionsCount, FormatCompactFloodStatus(flood), Color.FromArgb(190, 115, 0));
                    if (snap.CaptionsCount > 0)
                    {
                        if (snap.IsCaptionCapPaused) return (snap.CaptionsCount, "Резерв квоты", Color.FromArgb(190, 115, 0));
                        if (snap.IsCaptionsYieldingToUploads) return (snap.CaptionsCount, "Ждёт отправку", Color.FromArgb(190, 115, 0));
                        return (snap.CaptionsCount, snap.WriteDelayMs > 0 ? "Замедлено" : "Активно", snap.WriteDelayMs > 0 ? Color.FromArgb(190, 115, 0) : UITheme.TextMain);
                    }
                    return (0, "Пусто", UITheme.TextMuted);
                }
                case BackgroundTaskKind.VirtualForwards:
                {
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Forward);
                    if (snap.IsVirtualForwardsPaused) return (snap.VirtualForwardsCount, "На паузе", Color.FromArgb(180, 110, 10));
                    if (flood != null) return (snap.VirtualForwardsCount, FormatCompactFloodStatus(flood), flood.IsUploadStopped ? UITheme.TextDanger : Color.FromArgb(190, 115, 0));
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
                    if (flood != null && snap.DeletionsCount > 0) return (snap.DeletionsCount, FormatCompactFloodStatus(flood), Color.FromArgb(190, 115, 0));
                    if (snap.DeletionsCount > 0) return (snap.DeletionsCount, "Активно", UITheme.TextMain);
                    return (0, "Пусто", UITheme.TextMuted);
                }
                case BackgroundTaskKind.ChannelMigrations:
                {
                    var flood = snap.ActiveFloods.FirstOrDefault(f => f.Scope == FloodWaitScope.Forward);
                    if (snap.IsChannelMigrationsPaused) return (snap.ChannelMigrationsCount, "На паузе", Color.FromArgb(180, 110, 10));
                    if (flood != null) return (snap.ChannelMigrationsCount, FormatCompactFloodStatus(flood), flood.IsUploadStopped ? UITheme.TextDanger : Color.FromArgb(190, 115, 0));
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
                    if (flood != null) return (snap.UploadsCount, FormatCompactFloodStatus(flood), flood.IsUploadStopped ? UITheme.TextDanger : Color.FromArgb(190, 115, 0));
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
                    if (flood != null) return (snap.DownloadsCount, FormatCompactFloodStatus(flood), Color.FromArgb(190, 115, 0));
                    if (snap.DownloadsCount > 0) return (snap.DownloadsCount, "Передача", Color.FromArgb(20, 100, 185));
                    return (0, "Пусто", UITheme.TextMuted);
                }
                case BackgroundTaskKind.Limits:
                default:
                {
                    if (snap.ActiveFloodsCount > 0)
                    {
                        bool hasStop = snap.ActiveFloods.Any(f => f.IsUploadStopped);
                        bool allPremium = snap.ActiveFloods.All(f => f.IsPremiumWait);
                        return (snap.ActiveFloodsCount, allPremium ? "FLOOD_PREMIUM" : "FLOOD_WAIT", hasStop ? UITheme.TextDanger : Color.FromArgb(190, 115, 0));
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

        private static string FormatFloodCode(ActiveFloodBannerState flood) =>
            flood.IsPremiumWait ? "FLOOD_PREMIUM_WAIT" : "FLOOD_WAIT";

        private static string FormatCompactFloodStatus(ActiveFloodBannerState flood) =>
            $"{(flood.IsPremiumWait ? "PREMIUM" : "FLOOD")} {FormatDuration(flood.RemainingSeconds)}";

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
