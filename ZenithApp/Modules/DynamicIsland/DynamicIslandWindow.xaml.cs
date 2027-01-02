using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ZenithApp.Core.Logging;
using ZenithApp.Modules.NextSession;
using ZenithApp.Modules.Screenshot;

namespace ZenithApp.Modules.DynamicIsland;

public partial class DynamicIslandWindow : Window, IDynamicIslandHost
{
    private enum IslandVisualMode
    {
        HiddenNotch,
        CompactIdle,
        DropTarget,
        Notification,
        Countdown,
        ExpandedDrawer
    }

    private enum IslandTab
    {
        Media,
        Timer,
        Files
    }

    private enum PomoPhase
    {
        Focus,
        ShortBreak,
        LongBreak
    }

    private const double CanvasWidth = 480.0;
    private const double CanvasHeight = 520.0;
    private const double PopupCardWidth = 416.0;
    private const double NotificationCardWidth = 350.0;
    private const double NotificationProgressWidth = 314.0;
    private const double CompactPillHeight = 36.0;

    public static readonly DependencyProperty PillRadiusProperty = DependencyProperty.Register(
        nameof(PillRadius),
        typeof(double),
        typeof(DynamicIslandWindow),
        new PropertyMetadata(18.0, (d, e) =>
        {
            var w = (DynamicIslandWindow)d;
            w.PillContainer.CornerRadius = new CornerRadius(Math.Max(0, (double)e.NewValue));
        }));

    public double PillRadius
    {
        get => (double)GetValue(PillRadiusProperty);
        set => SetValue(PillRadiusProperty, value);
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly nint HWND_TOPMOST = new(-1);

    private static readonly Brush DragHitBridgeBrush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern nint SetWindowLongPtr64(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

    private readonly DynamicIslandModule _module;
    private readonly DynamicIslandShelfService _shelfService;
    private readonly IslandMediaService _mediaService;
    private readonly IAppLogger _logger;

    private readonly DispatcherTimer _notificationTimer;
    private readonly DispatcherTimer _autoCollapseTimer;
    private readonly DispatcherTimer _dragLeaveDebounceTimer;
    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _fullscreenCheckTimer;
    private readonly DispatcherTimer _mediaTickTimer;
    private readonly DispatcherTimer _userTimer;
    private readonly DispatcherTimer _pomoTimer;

    private DynamicIslandSettings _settings = new();
    private IslandMediaState _mediaState = IslandMediaState.Empty;
    private IslandVisualMode _currentMode = IslandVisualMode.CompactIdle;
    private IslandVisualMode _modeBeforeDrag = IslandVisualMode.CompactIdle;
    private IslandTab _activeTab = IslandTab.Media;

    private bool _isClosing;
    private bool _isPointerInside;
    private bool _isDraggingOver;
    private bool _isDraggingOut;
    private bool _isDrawerPinned;
    private bool _isHiddenByFullscreen;
    private bool _isManuallyHidden;
    private bool _isSeekDragging;
    private bool _updatingSeekSlider;
    private ImageSource? _lastArtWashSource;
    private Brush? _lastArtWashBrush;

    // Built-in quick timer state
    private int _pickerHours;
    private int _pickerMinutes = 5;
    private int _pickerSeconds;
    private TimeSpan _userTimerRemaining = TimeSpan.FromMinutes(5);
    private DateTime _userTimerEndUtc;
    private bool _isUserTimerRunning;
    private bool _isUserTimerPaused;
    private bool _isTimerPomodoroSubTab;
    private string? _activeDrumTag;
    private double _drumDragLastY;
    private bool _drumDragMoved;
    private int _drumWheelDeltaH;
    private int _drumWheelDeltaM;
    private int _drumWheelDeltaS;
    private long _lastDrumWheelMs;
    private bool _compactPreferTimer;
    private long _lastCompactWheelMs;

    // Pomodoro state
    private int _pomoFocusMinutes = 25;
    private int _pomoShortBreakMinutes = 5;
    private int _pomoLongBreakMinutes = 15;
    private PomoPhase _pomoPhase = PomoPhase.Focus;
    private int _pomoCycleIndex = 1;
    private TimeSpan _pomoRemaining = TimeSpan.FromMinutes(25);
    private DateTime _pomoEndUtc;
    private bool _isPomoRunning;
    private bool _isPomoPaused;

    // Active notification state
    private bool _hasActiveNotification;
    private DateTime _notificationEndUtc;
    private TimeSpan _notificationRemainingOnPause;

    // Active NextSession countdown state
    private bool _hasActiveCountdown;
    private int _countdownTotalSeconds;
    private IReadOnlyList<string> _countdownPrograms = Array.Empty<string>();
    private string? _countdownMessagePreview;
    private readonly Stopwatch _countdownStopwatch = new();
    private TaskCompletionSource<NextSessionCountdownOutcome>? _countdownTcs;
    private CancellationTokenRegistration _countdownCancelReg;

    // Drag-out state
    private Point _dragStartPoint;
    private IslandShelfItem? _pendingDragItem;
    private bool _pendingDragAllFiles;
    private bool _pendingDragAllText;

    public DynamicIslandWindow(
        DynamicIslandModule module,
        DynamicIslandShelfService shelfService,
        IslandMediaService mediaService,
        IAppLogger logger)
    {
        InitializeComponent();

        _module = module;
        _shelfService = shelfService;
        _mediaService = mediaService;
        _logger = logger;

        _notificationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _notificationTimer.Tick += OnNotificationTimerTick;

        _autoCollapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(850) };
        _autoCollapseTimer.Tick += OnAutoCollapseTick;

        _dragLeaveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
        _dragLeaveDebounceTimer.Tick += OnDragLeaveDebounceTick;

        _countdownTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _countdownTimer.Tick += OnCountdownTimerTick;

        _fullscreenCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _fullscreenCheckTimer.Tick += OnFullscreenCheckTick;

        _mediaTickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _mediaTickTimer.Tick += (_, _) => UpdateMediaTimelineVisuals();

        _userTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _userTimer.Tick += OnUserTimerTick;

        _pomoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _pomoTimer.Tick += OnPomoTick;

        UpdateTabVisuals();
        SelectTimerSubTab(pomodoro: false);
        UpdateUserTimerVisuals();
        UpdatePomodoroVisuals();

        Loaded += (_, _) =>
        {
            PositionCanvasWindow();
            TransitionToBestIdleOrActiveMode();
            _fullscreenCheckTimer.Start();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        nint exStyle = nint.Size == 8 ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE) : GetWindowLong32(hwnd, GWL_EXSTYLE);
        exStyle = (nint)((long)exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        if (nint.Size == 8)
            SetWindowLongPtr64(hwnd, GWL_EXSTYLE, exStyle);
        else
            SetWindowLong32(hwnd, GWL_EXSTYLE, (int)exStyle);
    }

    public void ApplySettings(DynamicIslandSettings settings)
    {
        RunOnUiThread(() =>
        {
            _settings = settings;
            if (!_settings.HideInFullscreen && _isHiddenByFullscreen)
            {
                _isHiddenByFullscreen = false;
                if (!_isManuallyHidden)
                {
                    Visibility = Visibility.Visible;
                }
            }
            PositionCanvasWindow();
            UpdateMediaVisuals();
            TransitionToBestIdleOrActiveMode();
        });
    }

    public void RefreshShelf()
    {
        RunOnUiThread(() =>
        {
            var items = _shelfService.GetItems();
            ShelfItemsControl.ItemsSource = items;

            bool hasItems = items.Count > 0;
            ShelfEmptyBox.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            ShelfScrollViewer.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
            BtnClearShelf.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;

            TxtDrawerShelfSummary.Text = hasItems
                ? $"· Элементов: {items.Count}"
                : "· Пусто";

            int fileCount = items.Count(i => i.IsFileOrFolder);
            int textCount = items.Count - fileCount;

            BtnDragAllFiles.Visibility = fileCount >= 2 ? Visibility.Visible : Visibility.Collapsed;
            TxtDragAllFiles.Text = $"Перетащить файлы ({fileCount})";
            Grid.SetColumnSpan(BtnDragAllFiles, textCount >= 2 ? 1 : 2);

            BtnDragAllText.Visibility = textCount >= 2 ? Visibility.Visible : Visibility.Collapsed;
            TxtDragAllText.Text = $"Перетащить текст ({textCount})";
            if (fileCount < 2)
            {
                Grid.SetColumn(BtnDragAllText, 0);
                Grid.SetColumnSpan(BtnDragAllText, 2);
            }
            else
            {
                Grid.SetColumn(BtnDragAllText, 1);
                Grid.SetColumnSpan(BtnDragAllText, 1);
            }

            BulkDragPanel.Visibility = (fileCount >= 2 || textCount >= 2)
                ? Visibility.Visible
                : Visibility.Collapsed;

            UpdateNotchVisuals();
            TransitionToBestIdleOrActiveMode();
        });
    }

    public void UpdateMediaState(IslandMediaState state)
    {
        RunOnUiThread(() =>
        {
            _mediaState = state ?? IslandMediaState.Empty;
            UpdateMediaVisuals();
            UpdateNotchVisuals();
            TransitionToBestIdleOrActiveMode();
        });
    }

    public void ShowNotification(string message, string? title, ToastNotificationType type, int durationSeconds)
    {
        RunOnUiThread(() =>
        {
            if (_isClosing) return;

            EnsureVisibleOverFullscreen();

            TxtNotifTitle.Text = !string.IsNullOrWhiteSpace(title)
                ? title.Trim()
                : type switch
                {
                    ToastNotificationType.Error => "Zenith — Ошибка",
                    ToastNotificationType.Info => "Zenith — Информация",
                    _ => "Zenith Utility"
                };
            TxtNotifMessage.Text = message.Trim();

            var (accent, bg, glyph) = type switch
            {
                ToastNotificationType.Error => (
                    Color.FromRgb(239, 68, 68),
                    Color.FromArgb(40, 239, 68, 68),
                    "✕"),
                ToastNotificationType.Info => (
                    Color.FromRgb(59, 130, 246),
                    Color.FromArgb(40, 59, 130, 246),
                    "i"),
                _ => (
                    Color.FromRgb(16, 185, 129),
                    Color.FromArgb(40, 16, 185, 129),
                    "✓")
            };

            var accentBrush = new SolidColorBrush(accent);
            NotifIconBadge.Background = new SolidColorBrush(bg);
            NotifIconBadge.BorderBrush = accentBrush;
            TxtNotifGlyph.Text = glyph;
            TxtNotifGlyph.Foreground = accentBrush;
            NotifProgressBar.Background = accentBrush;

            var duration = TimeSpan.FromSeconds(Math.Clamp(durationSeconds, 1, 15));
            _hasActiveNotification = true;
            _notificationEndUtc = DateTime.UtcNow.Add(duration);
            _notificationRemainingOnPause = duration;

            AnimateNotifProgressBar(duration);
            _notificationTimer.Start();
            TriggerDroplet(0.85);

            TransitionToBestIdleOrActiveMode();
        });
    }

    public Task<NextSessionCountdownOutcome> WaitWithCountdownAsync(
        int delaySeconds,
        IReadOnlyList<string> programNames,
        string? messagePreview,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<NextSessionCountdownOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        RunOnUiThread(() =>
        {
            if (_isClosing)
            {
                tcs.TrySetResult(NextSessionCountdownOutcome.Cancelled);
                return;
            }

            FinishActiveCountdown(NextSessionCountdownOutcome.Cancelled);

            _countdownTcs = tcs;
            _countdownTotalSeconds = Math.Max(1, delaySeconds);
            _countdownPrograms = (programNames ?? Array.Empty<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .ToList();
            _countdownMessagePreview = messagePreview;
            _hasActiveCountdown = true;

            TxtCountdownSummary.Text = BuildProgramsSummary(_countdownPrograms);
            if (!string.IsNullOrWhiteSpace(_countdownMessagePreview))
            {
                TxtCountdownNote.Text = $"«{_countdownMessagePreview.Trim()}»";
                TxtCountdownNote.Visibility = Visibility.Visible;
            }
            else
            {
                TxtCountdownNote.Visibility = Visibility.Collapsed;
            }

            if (cancellationToken.CanBeCanceled)
            {
                _countdownCancelReg = cancellationToken.Register(() =>
                {
                    RunOnUiThread(() => FinishActiveCountdown(NextSessionCountdownOutcome.Cancelled));
                });
            }

            EnsureVisibleOverFullscreen();
            UpdateCountdownVisuals(0);
            _countdownStopwatch.Restart();
            _countdownTimer.Start();
            TriggerDroplet(0.85);

            TransitionToBestIdleOrActiveMode();
        });

        return tcs.Task;
    }

    public void ExpandDrawer()
    {
        RunOnUiThread(() =>
        {
            if (_isClosing) return;
            EnsureVisibleOverFullscreen();
            if (!_mediaState.HasSession && _shelfService.Count > 0)
            {
                SelectTab(IslandTab.Files, animate: false);
            }
            else if (_mediaState.HasSession)
            {
                SelectTab(IslandTab.Media, animate: false);
            }
            _isDrawerPinned = true;
            _autoCollapseTimer.Stop();
            TransitionToBestIdleOrActiveMode();
        });
    }

    public void CloseHost()
    {
        RunOnUiThread(() =>
        {
            if (_isClosing) return;
            _isClosing = true;

            _notificationTimer.Stop();
            _autoCollapseTimer.Stop();
            _dragLeaveDebounceTimer.Stop();
            _countdownTimer.Stop();
            _fullscreenCheckTimer.Stop();
            _mediaTickTimer.Stop();
            _userTimer.Stop();
            _pomoTimer.Stop();
            FinishActiveCountdown(NextSessionCountdownOutcome.Cancelled);

            IslandSprings.StopAllFor(PillContainer);
            IslandSprings.StopAllFor(PillScale);
            IslandSprings.StopAllFor(this);
            IslandSprings.StopAllFor(PillSheen);

            Close();
        });
    }

    private void TransitionToBestIdleOrActiveMode()
    {
        if (_isClosing) return;

        IslandVisualMode nextMode;
        if (_isDraggingOver)
        {
            nextMode = IslandVisualMode.DropTarget;
        }
        else if (_hasActiveCountdown)
        {
            nextMode = IslandVisualMode.Countdown;
        }
        else if (_hasActiveNotification)
        {
            nextMode = IslandVisualMode.Notification;
        }
        else if (_isDrawerPinned)
        {
            nextMode = IslandVisualMode.ExpandedDrawer;
        }
        else if (_settings.AutoHideWhenIdle && !_isPointerInside && !ShouldKeepCompactVisibleWhenIdle())
        {
            nextMode = IslandVisualMode.HiddenNotch;
        }
        else
        {
            nextMode = IslandVisualMode.CompactIdle;
        }

        ApplyVisualMode(nextMode);
    }

    private bool HasCompactMedia => _settings.ShowMediaControls && _mediaState.HasSession;
    private bool HasActiveClockTimer => _isUserTimerRunning || _isUserTimerPaused;
    private bool HasActivePomoTimer => _isPomoRunning || _isPomoPaused;
    private bool HasActiveUserTimer => HasActiveClockTimer || HasActivePomoTimer;

    private bool ShouldKeepCompactVisibleWhenIdle()
    {
        return (HasCompactMedia && _mediaState.IsPlaying) || HasActiveUserTimer;
    }

    private static bool IsPopupMode(IslandVisualMode mode)
    {
        return mode is IslandVisualMode.DropTarget
            or IslandVisualMode.Notification
            or IslandVisualMode.Countdown
            or IslandVisualMode.ExpandedDrawer;
    }

    private void ApplyVisualMode(IslandVisualMode mode)
    {
        bool wasPopup = IsPopupMode(_currentMode);
        bool isPopup = IsPopupMode(mode);
        bool modeChanged = _currentMode != mode;
        _currentMode = mode;

        PositionCanvasWindow();
        UpdateNotchVisuals();
        UpdateArtWash(_mediaState.Thumbnail);

        // Невидимый мостик 1/255 alpha только во время перетаскивания, чтобы зазор не мигал DragLeave
        RootGrid.Background = _isDraggingOver ? DragHitBridgeBrush : null;

        ViewHiddenNotch.Visibility = mode == IslandVisualMode.HiddenNotch ? Visibility.Visible : Visibility.Collapsed;
        ViewCompactNotch.Visibility = mode == IslandVisualMode.CompactIdle ? Visibility.Visible : Visibility.Collapsed;
        ViewDropTarget.Visibility = mode == IslandVisualMode.DropTarget ? Visibility.Visible : Visibility.Collapsed;
        ViewNotification.Visibility = mode == IslandVisualMode.Notification ? Visibility.Visible : Visibility.Collapsed;
        ViewCountdown.Visibility = mode == IslandVisualMode.Countdown ? Visibility.Visible : Visibility.Collapsed;
        ViewExpandedDrawer.Visibility = mode == IslandVisualMode.ExpandedDrawer ? Visibility.Visible : Visibility.Collapsed;

        // Стеклянный материал капсулы в стиле WinOrbit
        PillContainer.Background = mode == IslandVisualMode.DropTarget
            ? new SolidColorBrush(Color.FromArgb(224, 14, 22, 38))
            : new SolidColorBrush(Color.FromArgb(236, 13, 16, 23));
        PillContainer.BorderBrush = mode == IslandVisualMode.DropTarget
            ? new SolidColorBrush(Color.FromArgb(170, 96, 165, 250))
            : new SolidColorBrush(Color.FromArgb(66, 255, 255, 255));
        PillContainer.Cursor = isPopup && mode != IslandVisualMode.Notification ? Cursors.Arrow : Cursors.Hand;

        var (targetWidth, targetHeight, targetRadius) = MeasureTargetPillSize(mode);

        if (isPopup)
        {
            if (mode == IslandVisualMode.ExpandedDrawer)
            {
                UpdateTabVisuals();
                UpdateMediaTimelineVisuals();
                UpdateMediaTickTimer();
            }
            else
            {
                _mediaTickTimer.Stop();
            }

            IslandSprings.Scale(PillScale, 1.0, 0.34, 0.8);
            IslandSprings.To(PillContainer, WidthProperty, targetWidth, 0.40, 0.78);
            IslandSprings.To(PillContainer, HeightProperty, targetHeight, 0.40, 0.78);
            IslandSprings.To(this, PillRadiusProperty, targetRadius, 0.40, 0.78);

            if (!wasPopup || modeChanged)
            {
                FrameworkElement? activeView = mode switch
                {
                    IslandVisualMode.DropTarget => ViewDropTarget,
                    IslandVisualMode.Notification => ViewNotification,
                    IslandVisualMode.Countdown => ViewCountdown,
                    IslandVisualMode.ExpandedDrawer => ViewExpandedDrawer,
                    _ => null
                };
                if (activeView != null)
                {
                    AnimateContentIn(activeView);
                }
            }
        }
        else
        {
            _mediaTickTimer.Stop();
            double closeDampW = IslandSprings.Within(0.84, PillContainer.Width - targetWidth, targetWidth / 5.0);
            double closeDampH = IslandSprings.Within(0.86, PillContainer.Height - targetHeight, targetHeight / 4.0);

            IslandSprings.To(PillContainer, WidthProperty, targetWidth, 0.34, closeDampW);
            IslandSprings.To(PillContainer, HeightProperty, targetHeight, 0.34, closeDampH);
            IslandSprings.To(this, PillRadiusProperty, targetRadius, 0.34, 0.86);

            if (wasPopup || modeChanged)
            {
                FrameworkElement compactView = mode == IslandVisualMode.HiddenNotch ? ViewHiddenNotch : ViewCompactNotch;
                AnimateContentIn(compactView, 140);
            }
        }
    }

    private (double Width, double Height, double Radius) MeasureTargetPillSize(IslandVisualMode mode)
    {
        switch (mode)
        {
            case IslandVisualMode.HiddenNotch:
                return (108.0, 8.0, 4.0);

            case IslandVisualMode.CompactIdle:
            {
                bool hasMedia = HasCompactMedia;
                bool hasTimer = HasActiveUserTimer;
                bool showTimer = hasTimer && (_compactPreferTimer || !hasMedia);
                bool canSwitch = hasMedia && hasTimer;
                double extraArrows = canSwitch ? 36.0 : 0.0;

                double compactWidth;
                if (showTimer)
                {
                    compactWidth = (_shelfService.Count > 0 ? 256.0 : 218.0) + extraArrows;
                }
                else if (hasMedia)
                {
                    compactWidth = (_shelfService.Count > 0 ? 334.0 : 308.0) + extraArrows;
                }
                else
                {
                    compactWidth = _shelfService.Count > 0 ? 218.0 : 192.0;
                }
                return (compactWidth, CompactPillHeight, 18.0);
            }

            case IslandVisualMode.DropTarget:
                return (360.0, 118.0, 22.0);

            default:
            {
                FrameworkElement? activeView = mode switch
                {
                    IslandVisualMode.Notification => ViewNotification,
                    IslandVisualMode.Countdown => ViewCountdown,
                    IslandVisualMode.ExpandedDrawer => ViewExpandedDrawer,
                    _ => null
                };
                if (activeView == null)
                {
                    return (PopupCardWidth, 120.0, 22.0);
                }

                double targetW = mode == IslandVisualMode.Notification ? NotificationCardWidth : PopupCardWidth;
                activeView.UpdateLayout();
                activeView.Measure(new Size(targetW - 2, double.PositiveInfinity));
                double measuredHeight = Math.Clamp(Math.Ceiling(activeView.DesiredSize.Height) + 12, 68.0, 480.0);
                return (targetW, measuredHeight, 22.0);
            }
        }
    }

    private void AnimateContentIn(FrameworkElement element, int durationMs = 190)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 0.0;
        var anim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        element.BeginAnimation(OpacityProperty, anim);
    }

    private void TriggerDroplet(double strength)
    {
        if (IsPopupMode(_currentMode)) return;
        IslandSprings.Kick(PillScale, ScaleTransform.ScaleYProperty, 0.75 * strength, 1.0, 0.34, 0.60);
        IslandSprings.Kick(PillScale, ScaleTransform.ScaleXProperty, -0.20 * strength, 1.0, 0.34, 0.68);
    }

    private void UpdateNotchVisuals()
    {
        int shelfCount = _shelfService.Count;
        bool hasMedia = HasCompactMedia;
        bool hasTimer = HasActiveUserTimer;
        bool showTimer = !_isDraggingOver && hasTimer && (_compactPreferTimer || !hasMedia);
        bool showMedia = !_isDraggingOver && !showTimer && hasMedia;
        bool canSwitch = !_isDraggingOver && hasMedia && hasTimer;

        BtnCompactPrevPage.Visibility = canSwitch ? Visibility.Visible : Visibility.Collapsed;
        BtnCompactNextPage.Visibility = canSwitch ? Visibility.Visible : Visibility.Collapsed;

        if (_isDraggingOver)
        {
            CompactStatusDot.Visibility = Visibility.Visible;
            CompactMediaThumbBorder.Visibility = Visibility.Collapsed;
            CompactTimerGlyph.Visibility = Visibility.Collapsed;
            CompactMediaControls.Visibility = Visibility.Collapsed;
            CompactTimerControls.Visibility = Visibility.Collapsed;
            CompactStatusDot.Background = new SolidColorBrush(Color.FromRgb(96, 165, 250));
            TxtCompactStatus.HorizontalAlignment = HorizontalAlignment.Center;
            TxtCompactStatus.Text = "Сбросьте ниже";
        }
        else if (showTimer)
        {
            CompactStatusDot.Visibility = Visibility.Collapsed;
            CompactMediaThumbBorder.Visibility = Visibility.Collapsed;
            CompactTimerGlyph.Visibility = Visibility.Visible;
            CompactMediaControls.Visibility = Visibility.Collapsed;
            CompactTimerControls.Visibility = Visibility.Visible;

            var t = HasActiveClockTimer ? _userTimerRemaining : _pomoRemaining;
            bool isPomoOnly = !HasActiveClockTimer && HasActivePomoTimer;
            CompactTimerGlyph.Text = isPomoOnly ? "🍅" : "\uE916";
            CompactTimerGlyph.FontFamily = new FontFamily(isPomoOnly ? "Segoe UI Emoji" : "Segoe MDL2 Assets");
            TxtCompactStatus.HorizontalAlignment = HorizontalAlignment.Center;
            TxtCompactStatus.Text = t.TotalHours >= 1
                ? $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}"
                : $"{t.Minutes:D2}:{t.Seconds:D2}";
            bool isRunningNow = HasActiveClockTimer ? _isUserTimerRunning : _isPomoRunning;
            TxtCompactTimerPlayIcon.Text = isRunningNow ? "\uE769" : "\uE768";
        }
        else if (showMedia)
        {
            CompactStatusDot.Visibility = Visibility.Collapsed;
            CompactMediaThumbBorder.Visibility = Visibility.Visible;
            CompactTimerGlyph.Visibility = Visibility.Collapsed;
            CompactMediaControls.Visibility = Visibility.Visible;
            CompactTimerControls.Visibility = Visibility.Collapsed;
            ImgCompactMediaThumb.Source = _mediaState.Thumbnail;
            TxtCompactPlayPauseIcon.Text = _mediaState.IsPlaying ? "\uE769" : "\uE768";
            TxtCompactStatus.HorizontalAlignment = HorizontalAlignment.Left;
            TxtCompactStatus.Text = string.IsNullOrWhiteSpace(_mediaState.Artist)
                ? _mediaState.Title
                : $"{_mediaState.Title} · {_mediaState.Artist}";
        }
        else if (shelfCount > 0)
        {
            CompactStatusDot.Visibility = Visibility.Visible;
            CompactMediaThumbBorder.Visibility = Visibility.Collapsed;
            CompactTimerGlyph.Visibility = Visibility.Collapsed;
            CompactMediaControls.Visibility = Visibility.Collapsed;
            CompactTimerControls.Visibility = Visibility.Collapsed;
            CompactStatusDot.Background = new SolidColorBrush(Color.FromRgb(59, 130, 246));
            TxtCompactStatus.HorizontalAlignment = HorizontalAlignment.Center;
            TxtCompactStatus.Text = "Полка";
        }
        else
        {
            CompactStatusDot.Visibility = Visibility.Visible;
            CompactMediaThumbBorder.Visibility = Visibility.Collapsed;
            CompactTimerGlyph.Visibility = Visibility.Collapsed;
            CompactMediaControls.Visibility = Visibility.Collapsed;
            CompactTimerControls.Visibility = Visibility.Collapsed;
            CompactStatusDot.Background = new SolidColorBrush(Color.FromRgb(59, 130, 246));
            TxtCompactStatus.HorizontalAlignment = HorizontalAlignment.Center;
            TxtCompactStatus.Text = "Zenith";
        }

        if (shelfCount > 0)
        {
            TxtCompactShelfCount.Text = shelfCount.ToString();
            CompactShelfBadge.Visibility = Visibility.Visible;
        }
        else
        {
            CompactShelfBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateMediaVisuals()
    {
        bool showMedia = _settings.ShowMediaControls && _mediaState.HasSession;
        MediaEmptyBox.Visibility = showMedia ? Visibility.Collapsed : Visibility.Visible;
        MediaBodyBox.Visibility = showMedia ? Visibility.Visible : Visibility.Collapsed;

        if (!showMedia)
        {
            _mediaTickTimer.Stop();
            IslandSprings.To(ArtWashOverlay, OpacityProperty, 0.0, 0.35, IslandSprings.Smooth);
            return;
        }

        TxtMediaTitle.Text = _mediaState.Title;
        TxtMediaArtist.Text = string.IsNullOrWhiteSpace(_mediaState.Artist)
            ? _mediaState.AppName
            : _mediaState.Artist;
        if (!string.IsNullOrWhiteSpace(_mediaState.AppName))
        {
            TxtMediaSource.Text = _mediaState.AppName.ToUpperInvariant();
            TxtMediaSource.Visibility = Visibility.Visible;
        }
        else
        {
            TxtMediaSource.Visibility = Visibility.Collapsed;
        }

        TxtMediaPlayPauseIcon.Text = _mediaState.IsPlaying ? "\uE769" : "\uE768";
        ImgMediaThumb.Source = _mediaState.Thumbnail;

        UpdateArtWash(_mediaState.Thumbnail);
        UpdateMediaTimelineVisuals();
        UpdateMediaTickTimer();
    }

    private void UpdateMediaTickTimer()
    {
        if (_currentMode == IslandVisualMode.ExpandedDrawer &&
            _activeTab == IslandTab.Media &&
            _settings.ShowMediaControls &&
            _mediaState.HasSession &&
            _mediaState.IsPlaying &&
            _mediaState.Duration > TimeSpan.Zero)
        {
            if (!_mediaTickTimer.IsEnabled) _mediaTickTimer.Start();
        }
        else
        {
            _mediaTickTimer.Stop();
        }
    }

    private void UpdateMediaTimelineVisuals()
    {
        var duration = _mediaState.Duration;
        bool hasTimeline = duration > TimeSpan.Zero;
        MediaTimelineRow.Visibility = hasTimeline ? Visibility.Visible : Visibility.Collapsed;

        if (!hasTimeline) return;

        var pos = ComputeCurrentMediaPosition();
        if (!_isSeekDragging)
        {
            _updatingSeekSlider = true;
            MediaSeekSlider.Value = Math.Clamp(pos.TotalSeconds / duration.TotalSeconds, 0.0, 1.0);
            _updatingSeekSlider = false;
            TxtMediaPos.Text = FormatClock(pos);
        }

        MediaSeekSlider.IsEnabled = _mediaState.CanSeek;
        TxtMediaDur.Text = FormatClock(duration);
    }

    private TimeSpan ComputeCurrentMediaPosition()
    {
        var pos = _mediaState.Position;
        if (_mediaState.IsPlaying)
        {
            var elapsed = DateTimeOffset.UtcNow - _mediaState.PositionUpdatedAt;
            if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(10))
            {
                pos += elapsed;
            }
        }
        if (_mediaState.Duration > TimeSpan.Zero && pos > _mediaState.Duration)
        {
            pos = _mediaState.Duration;
        }
        return pos < TimeSpan.Zero ? TimeSpan.Zero : pos;
    }

    private static string FormatClock(TimeSpan ts)
    {
        if (ts.TotalHours >= 1)
        {
            return $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
        return $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    private void UpdateArtWash(ImageSource? source)
    {
        bool showCompactMedia = _currentMode == IslandVisualMode.CompactIdle && !(HasActiveUserTimer && _compactPreferTimer);
        bool musicVisible = _settings.ShowMediaControls &&
                            _mediaState.HasSession &&
                            (showCompactMedia ||
                             (_currentMode == IslandVisualMode.ExpandedDrawer && _activeTab == IslandTab.Media));

        if (!musicVisible || source is not System.Windows.Media.Imaging.BitmapSource bmp)
        {
            IslandSprings.To(ArtWashOverlay, OpacityProperty, 0.0, 0.40, IslandSprings.Smooth);
            return;
        }

        if (ReferenceEquals(source, _lastArtWashSource) && _lastArtWashBrush != null)
        {
            ArtWashOverlay.Background = _lastArtWashBrush;
            IslandSprings.To(ArtWashOverlay, OpacityProperty, 1.0, 0.45, IslandSprings.Smooth);
            return;
        }

        try
        {
            var scaled = new System.Windows.Media.Imaging.TransformedBitmap(
                bmp,
                new ScaleTransform(12.0 / Math.Max(1, bmp.PixelWidth), 12.0 / Math.Max(1, bmp.PixelHeight)));
            var stride = 12 * 4;
            var pixels = new byte[12 * stride];
            var formatted = new System.Windows.Media.Imaging.FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            formatted.CopyPixels(pixels, stride, 0);

            long rSum = 0, gSum = 0, bSum = 0;
            int count = 0;
            byte bestR = 59, bestG = 130, bestB = 246;
            int bestScore = -1;

            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte b = pixels[i];
                byte g = pixels[i + 1];
                byte r = pixels[i + 2];
                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                int chroma = max - min;
                int luma = r + g + b;

                if (luma > 45)
                {
                    rSum += r;
                    gSum += g;
                    bSum += b;
                    count++;
                }

                int score = chroma * 2 + (luma > 70 && luma < 660 ? max : 0);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestR = r;
                    bestG = g;
                    bestB = b;
                }
            }

            if (count == 0)
            {
                IslandSprings.To(ArtWashOverlay, OpacityProperty, 0.0, 0.40, IslandSprings.Smooth);
                return;
            }

            var avg = Color.FromRgb((byte)(rSum / count), (byte)(gSum / count), (byte)(bSum / count));
            var accent = Color.FromRgb(bestR, bestG, bestB);

            var washBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            washBrush.GradientStops.Add(new GradientStop(Color.FromArgb(145, accent.R, accent.G, accent.B), 0.0));
            washBrush.GradientStops.Add(new GradientStop(Color.FromArgb(80, avg.R, avg.G, avg.B), 0.52));
            washBrush.GradientStops.Add(new GradientStop(Color.FromArgb(22, avg.R, avg.G, avg.B), 1.0));
            washBrush.Freeze();

            _lastArtWashSource = source;
            _lastArtWashBrush = washBrush;
            ArtWashOverlay.Background = washBrush;
            IslandSprings.To(ArtWashOverlay, OpacityProperty, 1.0, 0.45, IslandSprings.Smooth);
        }
        catch
        {
            IslandSprings.To(ArtWashOverlay, OpacityProperty, 0.0, 0.40, IslandSprings.Smooth);
        }
    }

    private void SelectTab(IslandTab tab, bool animate = true)
    {
        if (_activeTab == tab && animate)
        {
            UpdateTabVisuals();
            return;
        }

        _activeTab = tab;
        UpdateTabVisuals();
        UpdateMediaTickTimer();
        UpdateArtWash(_mediaState.Thumbnail);

        if (_currentMode == IslandVisualMode.ExpandedDrawer && animate)
        {
            FrameworkElement view = tab switch
            {
                IslandTab.Media => TabMedia,
                IslandTab.Timer => TabTimer,
                _ => TabFiles
            };
            AnimateContentIn(view, 160);

            var (targetWidth, targetHeight, targetRadius) = MeasureTargetPillSize(IslandVisualMode.ExpandedDrawer);
            IslandSprings.To(PillContainer, WidthProperty, targetWidth, 0.36, 0.80);
            IslandSprings.To(PillContainer, HeightProperty, targetHeight, 0.36, 0.80);
            IslandSprings.To(this, PillRadiusProperty, targetRadius, 0.36, 0.80);
        }
    }

    private void UpdateTabVisuals()
    {
        TabMedia.Visibility = _activeTab == IslandTab.Media ? Visibility.Visible : Visibility.Collapsed;
        TabTimer.Visibility = _activeTab == IslandTab.Timer ? Visibility.Visible : Visibility.Collapsed;
        TabFiles.Visibility = _activeTab == IslandTab.Files ? Visibility.Visible : Visibility.Collapsed;

        StyleTabButton(BtnTabMedia, _activeTab == IslandTab.Media);
        StyleTabButton(BtnTabTimer, _activeTab == IslandTab.Timer);
        StyleTabButton(BtnTabFiles, _activeTab == IslandTab.Files);
    }

    private static void StyleTabButton(Button button, bool active)
    {
        button.Background = active ? new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)) : Brushes.Transparent;
        button.Foreground = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(156, 163, 175));
    }

    private void OnTabMediaClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SelectTab(IslandTab.Media);
    }

    private void OnTabTimerClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SelectTab(IslandTab.Timer);
    }

    private void OnTabFilesClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SelectTab(IslandTab.Files);
    }

    private void OnSubTimerClockClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SelectTimerSubTab(pomodoro: false);
    }

    private void OnSubTimerPomodoroClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SelectTimerSubTab(pomodoro: true);
    }

    private void SelectTimerSubTab(bool pomodoro)
    {
        _isTimerPomodoroSubTab = pomodoro;
        TimerClockPanel.Visibility = pomodoro ? Visibility.Collapsed : Visibility.Visible;
        TimerPomodoroPanel.Visibility = pomodoro ? Visibility.Visible : Visibility.Collapsed;

        StyleTabButton(BtnSubTimerClock, !pomodoro);
        StyleTabButton(BtnSubTimerPomodoro, pomodoro);

        if (_currentMode == IslandVisualMode.ExpandedDrawer && _activeTab == IslandTab.Timer)
        {
            var (targetWidth, targetHeight, targetRadius) = MeasureTargetPillSize(IslandVisualMode.ExpandedDrawer);
            IslandSprings.To(PillContainer, WidthProperty, targetWidth, 0.34, 0.82);
            IslandSprings.To(PillContainer, HeightProperty, targetHeight, 0.34, 0.82);
            IslandSprings.To(this, PillRadiusProperty, targetRadius, 0.34, 0.82);
        }
    }

    private void StepDrum(string unit, int delta)
    {
        TranslateTransform? shift = null;
        switch (unit)
        {
            case "H":
                _pickerHours = (_pickerHours + delta + 24) % 24;
                shift = HourDrumShift;
                break;
            case "M":
                _pickerMinutes = (_pickerMinutes + delta + 60) % 60;
                shift = MinDrumShift;
                break;
            case "S":
                _pickerSeconds = (_pickerSeconds + delta + 60) % 60;
                shift = SecDrumShift;
                break;
        }
        UpdateUserTimerVisuals();

        if (shift != null && delta != 0)
        {
            double startY = delta > 0 ? 18.0 : -18.0;
            IslandSprings.Stop(shift, TranslateTransform.YProperty);
            shift.Y = startY;
            IslandSprings.To(shift, TranslateTransform.YProperty, 0.0, 0.22, 0.84);
        }
    }

    private void OnCompactSwitchPageClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ToggleCompactActivityView();
    }

    private void OnCompactWheelSwitch(object sender, MouseWheelEventArgs e)
    {
        if (!HasCompactMedia || !HasActiveUserTimer) return;
        e.Handled = true;
        long now = Environment.TickCount64;
        if (now - _lastCompactWheelMs < 180) return;
        _lastCompactWheelMs = now;
        ToggleCompactActivityView();
    }

    private void ToggleCompactActivityView()
    {
        if (!HasCompactMedia || !HasActiveUserTimer) return;
        _compactPreferTimer = !_compactPreferTimer;
        UpdateNotchVisuals();
        UpdateArtWash(_mediaState.Thumbnail);

        if (_currentMode == IslandVisualMode.CompactIdle)
        {
            var (targetWidth, targetHeight, targetRadius) = MeasureTargetPillSize(IslandVisualMode.CompactIdle);
            IslandSprings.To(PillContainer, WidthProperty, targetWidth, 0.34, 0.80);
            IslandSprings.To(PillContainer, HeightProperty, targetHeight, 0.34, 0.80);
            IslandSprings.To(this, PillRadiusProperty, targetRadius, 0.34, 0.80);
            AnimateContentIn(ViewCompactNotch, 130);
        }
    }

    private void OnDrumHoursWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        HandleDrumWheel("H", ref _drumWheelDeltaH, e.Delta);
    }

    private void OnDrumMinutesWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        HandleDrumWheel("M", ref _drumWheelDeltaM, e.Delta);
    }

    private void OnDrumSecondsWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        HandleDrumWheel("S", ref _drumWheelDeltaS, e.Delta);
    }

    private void HandleDrumWheel(string unit, ref int accumulator, int delta)
    {
        accumulator += delta;
        const int threshold = 120;
        if (Math.Abs(accumulator) < threshold) return;

        int step = accumulator > 0 ? 1 : -1;
        accumulator %= threshold;

        long now = Environment.TickCount64;
        if (now - _lastDrumWheelMs < 45) return;
        _lastDrumWheelMs = now;

        StepDrum(unit, step);
    }

    private void OnDrumMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border b && b.Tag is string tag)
        {
            _activeDrumTag = tag;
            _drumDragLastY = e.GetPosition(b).Y;
            _drumDragMoved = false;
            b.CaptureMouse();
        }
    }

    private void OnDrumMouseMove(object sender, MouseEventArgs e)
    {
        if (_activeDrumTag == null || sender is not Border b || !b.IsMouseCaptured) return;
        double currentY = e.GetPosition(b).Y;
        double dy = currentY - _drumDragLastY;
        const double stepPx = 14.0;
        if (Math.Abs(dy) >= stepPx)
        {
            int steps = (int)(dy / stepPx);
            _drumDragLastY += steps * stepPx;
            _drumDragMoved = true;
            // Dragging up decreases Y (scrolls drum forward = +1), dragging down increases Y (-1)
            StepDrum(_activeDrumTag, -steps);
        }
    }

    private void OnDrumMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border b && b.IsMouseCaptured)
        {
            b.ReleaseMouseCapture();
        }
        if (_drumDragMoved)
        {
            e.Handled = true;
        }
        _activeDrumTag = null;
        _drumDragMoved = false;
    }

    private void OnDrumStepClick(object sender, MouseButtonEventArgs e)
    {
        if (_drumDragMoved) return;
        if (sender is FrameworkElement fe && fe.Tag is string spec)
        {
            var parts = spec.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[1], out int delta))
            {
                e.Handled = true;
                StepDrum(parts[0], delta);
            }
        }
    }

    private void OnUserTimerToggleClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isUserTimerRunning)
        {
            _userTimerRemaining = _userTimerEndUtc - DateTime.UtcNow;
            if (_userTimerRemaining < TimeSpan.Zero) _userTimerRemaining = TimeSpan.Zero;
            _isUserTimerRunning = false;
            _isUserTimerPaused = true;
            _userTimer.Stop();
        }
        else
        {
            if (!_isUserTimerPaused)
            {
                _userTimerRemaining = new TimeSpan(_pickerHours, _pickerMinutes, _pickerSeconds);
                if (_userTimerRemaining <= TimeSpan.Zero)
                {
                    return;
                }
            }

            _userTimerEndUtc = DateTime.UtcNow.Add(_userTimerRemaining);
            _isUserTimerRunning = true;
            _isUserTimerPaused = false;
            _userTimer.Start();
        }
        UpdateUserTimerVisuals();
    }

    private void OnUserTimerResetClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _isUserTimerRunning = false;
        _isUserTimerPaused = false;
        _userTimer.Stop();
        _userTimerRemaining = new TimeSpan(_pickerHours, _pickerMinutes, _pickerSeconds);
        UpdateUserTimerVisuals();
    }

    private void OnUserTimerTick(object? sender, EventArgs e)
    {
        if (!_isUserTimerRunning)
        {
            _userTimer.Stop();
            return;
        }

        var remaining = _userTimerEndUtc - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _isUserTimerRunning = false;
            _isUserTimerPaused = false;
            _userTimer.Stop();
            _userTimerRemaining = new TimeSpan(_pickerHours, _pickerMinutes, _pickerSeconds);
            UpdateUserTimerVisuals();
            ShowNotification("Время вышло!", "Таймер", ToastNotificationType.Success, 6);
            return;
        }

        _userTimerRemaining = remaining;
        UpdateUserTimerVisuals();
    }

    private void UpdateUserTimerVisuals()
    {
        TxtHourPrev.Text = ((_pickerHours + 23) % 24).ToString("D2");
        TxtHourCurr.Text = _pickerHours.ToString("D2");
        TxtHourNext.Text = ((_pickerHours + 1) % 24).ToString("D2");

        TxtMinPrev.Text = ((_pickerMinutes + 59) % 60).ToString("D2");
        TxtMinCurr.Text = _pickerMinutes.ToString("D2");
        TxtMinNext.Text = ((_pickerMinutes + 1) % 60).ToString("D2");

        TxtSecPrev.Text = ((_pickerSeconds + 59) % 60).ToString("D2");
        TxtSecCurr.Text = _pickerSeconds.ToString("D2");
        TxtSecNext.Text = ((_pickerSeconds + 1) % 60).ToString("D2");

        bool showRunning = _isUserTimerRunning || _isUserTimerPaused;
        bool visibilityChanged = (TimerPickerGrid.Visibility == Visibility.Visible) == showRunning;

        TimerPickerGrid.Visibility = showRunning ? Visibility.Collapsed : Visibility.Visible;
        TimerRunningPanel.Visibility = showRunning ? Visibility.Visible : Visibility.Collapsed;
        BtnUserTimerReset.Visibility = showRunning ? Visibility.Visible : Visibility.Collapsed;

        var display = _userTimerRemaining;
        TxtUserTimerDisplay.Text = $"{(int)display.TotalHours:D2}:{display.Minutes:D2}:{display.Seconds:D2}";
        TxtUserTimerStatus.Text = _isUserTimerRunning ? "Идёт отсчёт..." : "Пауза";
        TxtUserTimerPlayIcon.Text = _isUserTimerRunning ? "\uE769" : "\uE768";
        BtnUserTimerToggle.ToolTip = _isUserTimerRunning ? "Пауза" : "Пуск";

        if (visibilityChanged && _currentMode == IslandVisualMode.ExpandedDrawer && _activeTab == IslandTab.Timer)
        {
            var (targetWidth, targetHeight, targetRadius) = MeasureTargetPillSize(IslandVisualMode.ExpandedDrawer);
            IslandSprings.To(PillContainer, WidthProperty, targetWidth, 0.36, 0.82);
            IslandSprings.To(PillContainer, HeightProperty, targetHeight, 0.36, 0.82);
            IslandSprings.To(this, PillRadiusProperty, targetRadius, 0.36, 0.82);
        }

        if (_currentMode == IslandVisualMode.CompactIdle)
        {
            UpdateNotchVisuals();
            if (visibilityChanged)
            {
                var (targetWidth, targetHeight, targetRadius) = MeasureTargetPillSize(IslandVisualMode.CompactIdle);
                IslandSprings.To(PillContainer, WidthProperty, targetWidth, 0.34, 0.80);
                IslandSprings.To(PillContainer, HeightProperty, targetHeight, 0.34, 0.80);
                IslandSprings.To(this, PillRadiusProperty, targetRadius, 0.34, 0.80);
            }
        }
    }

    private void OnCompactTimerToggleClicked(object sender, RoutedEventArgs e)
    {
        if (HasActiveClockTimer)
            OnUserTimerToggleClicked(sender, e);
        else
            OnPomoToggleClicked(sender, e);
    }

    private void OnCompactTimerResetClicked(object sender, RoutedEventArgs e)
    {
        if (HasActiveClockTimer)
            OnUserTimerResetClicked(sender, e);
        else
            OnPomoResetClicked(sender, e);
    }

    private void OnPomoPresetClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int focusMin))
        {
            _isPomoRunning = false;
            _isPomoPaused = false;
            _pomoTimer.Stop();
            if (focusMin == 50)
            {
                _pomoFocusMinutes = 50;
                _pomoShortBreakMinutes = 10;
                _pomoLongBreakMinutes = 20;
            }
            else if (focusMin == 45)
            {
                _pomoFocusMinutes = 45;
                _pomoShortBreakMinutes = 15;
                _pomoLongBreakMinutes = 25;
            }
            else
            {
                _pomoFocusMinutes = 25;
                _pomoShortBreakMinutes = 5;
                _pomoLongBreakMinutes = 15;
            }
            _pomoPhase = PomoPhase.Focus;
            _pomoCycleIndex = 1;
            _pomoRemaining = TimeSpan.FromMinutes(_pomoFocusMinutes);
            UpdatePomodoroVisuals();
        }
    }

    private void OnPomoToggleClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_isPomoRunning)
        {
            _pomoRemaining = _pomoEndUtc - DateTime.UtcNow;
            if (_pomoRemaining < TimeSpan.Zero) _pomoRemaining = TimeSpan.Zero;
            _isPomoRunning = false;
            _isPomoPaused = true;
            _pomoTimer.Stop();
        }
        else
        {
            if (!_isPomoPaused && _pomoRemaining <= TimeSpan.Zero)
            {
                _pomoRemaining = GetPhaseDuration(_pomoPhase);
            }
            _pomoEndUtc = DateTime.UtcNow.Add(_pomoRemaining);
            _isPomoRunning = true;
            _isPomoPaused = false;
            _pomoTimer.Start();
        }
        UpdatePomodoroVisuals();
    }

    private void OnPomoResetClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _isPomoRunning = false;
        _isPomoPaused = false;
        _pomoTimer.Stop();
        _pomoPhase = PomoPhase.Focus;
        _pomoCycleIndex = 1;
        _pomoRemaining = TimeSpan.FromMinutes(_pomoFocusMinutes);
        UpdatePomodoroVisuals();
    }

    private void OnPomoSkipClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _isPomoRunning = false;
        _isPomoPaused = false;
        _pomoTimer.Stop();
        AdvancePomoPhase();
        UpdatePomodoroVisuals();
    }

    private void OnPomoTick(object? sender, EventArgs e)
    {
        if (!_isPomoRunning)
        {
            _pomoTimer.Stop();
            return;
        }

        var remaining = _pomoEndUtc - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _isPomoRunning = false;
            _isPomoPaused = false;
            _pomoTimer.Stop();

            string msg = _pomoPhase == PomoPhase.Focus
                ? "Сессия фокуса завершена! Время перерыва."
                : "Перерыв окончен — пора за фокус!";
            AdvancePomoPhase();
            UpdatePomodoroVisuals();
            ShowNotification(msg, "Помодоро", ToastNotificationType.Success, 6);
            return;
        }

        _pomoRemaining = remaining;
        UpdatePomodoroVisuals();
    }

    private TimeSpan GetPhaseDuration(PomoPhase phase) => phase switch
    {
        PomoPhase.ShortBreak => TimeSpan.FromMinutes(_pomoShortBreakMinutes),
        PomoPhase.LongBreak => TimeSpan.FromMinutes(_pomoLongBreakMinutes),
        _ => TimeSpan.FromMinutes(_pomoFocusMinutes)
    };

    private void AdvancePomoPhase()
    {
        if (_pomoPhase == PomoPhase.Focus)
        {
            if (_pomoCycleIndex >= 4)
            {
                _pomoPhase = PomoPhase.LongBreak;
            }
            else
            {
                _pomoPhase = PomoPhase.ShortBreak;
            }
        }
        else
        {
            _pomoCycleIndex = _pomoPhase == PomoPhase.LongBreak ? 1 : _pomoCycleIndex + 1;
            _pomoPhase = PomoPhase.Focus;
        }
        _pomoRemaining = GetPhaseDuration(_pomoPhase);
    }

    private void UpdatePomodoroVisuals()
    {
        var t = _pomoRemaining;
        TxtPomoDisplay.Text = $"{(int)t.TotalMinutes:D2}:{t.Seconds:D2}";
        TxtPomoPlayIcon.Text = _isPomoRunning ? "\uE769" : "\uE768";
        BtnPomoToggle.ToolTip = _isPomoRunning ? "Пауза" : "Пуск";

        var activeDot = _pomoPhase == PomoPhase.Focus
            ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
            : new SolidColorBrush(Color.FromRgb(16, 185, 129));
        var doneDot = new SolidColorBrush(Color.FromArgb(140, 239, 68, 68));
        var idleDot = new SolidColorBrush(Color.FromArgb(51, 255, 255, 255));

        System.Windows.Shapes.Ellipse[] dots = { PomoDot1, PomoDot2, PomoDot3, PomoDot4 };
        for (int i = 0; i < dots.Length; i++)
        {
            int idx = i + 1;
            dots[i].Fill = idx < _pomoCycleIndex ? doneDot : idx == _pomoCycleIndex ? activeDot : idleDot;
        }

        BtnPomoPreset25.Background = new SolidColorBrush(_pomoFocusMinutes == 25 ? Color.FromArgb(56, 255, 255, 255) : Color.FromArgb(24, 255, 255, 255));
        BtnPomoPreset45.Background = new SolidColorBrush(_pomoFocusMinutes == 45 ? Color.FromArgb(56, 255, 255, 255) : Color.FromArgb(24, 255, 255, 255));
        BtnPomoPreset50.Background = new SolidColorBrush(_pomoFocusMinutes == 50 ? Color.FromArgb(56, 255, 255, 255) : Color.FromArgb(24, 255, 255, 255));

        if (_currentMode == IslandVisualMode.CompactIdle)
        {
            UpdateNotchVisuals();
            var (targetWidth, targetHeight, targetRadius) = MeasureTargetPillSize(IslandVisualMode.CompactIdle);
            IslandSprings.To(PillContainer, WidthProperty, targetWidth, 0.34, 0.80);
            IslandSprings.To(PillContainer, HeightProperty, targetHeight, 0.34, 0.80);
            IslandSprings.To(this, PillRadiusProperty, targetRadius, 0.34, 0.80);
        }
    }

    #region Notification & Countdown Timers

    private void AnimateNotifProgressBar(TimeSpan duration)
    {
        NotifProgressBar.BeginAnimation(WidthProperty, null);
        NotifProgressBar.Width = NotificationProgressWidth;
        var shrink = new DoubleAnimation(NotificationProgressWidth, 0, duration);
        NotifProgressBar.BeginAnimation(WidthProperty, shrink);
    }

    private void OnNotificationTimerTick(object? sender, EventArgs e)
    {
        if (!_hasActiveNotification)
        {
            _notificationTimer.Stop();
            return;
        }

        if (_isPointerInside)
        {
            return;
        }

        if (DateTime.UtcNow >= _notificationEndUtc)
        {
            DismissActiveNotification();
        }
    }

    private void DismissActiveNotification()
    {
        _notificationTimer.Stop();
        _hasActiveNotification = false;
        NotifProgressBar.BeginAnimation(WidthProperty, null);
        TransitionToBestIdleOrActiveMode();
    }

    private void OnDismissNotificationClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        DismissActiveNotification();
    }

    private void OnCountdownTimerTick(object? sender, EventArgs e)
    {
        if (!_hasActiveCountdown)
        {
            _countdownTimer.Stop();
            return;
        }

        var totalMs = _countdownTotalSeconds * 1000.0;
        var elapsedMs = _countdownStopwatch.Elapsed.TotalMilliseconds;
        if (elapsedMs >= totalMs)
        {
            UpdateCountdownVisuals(1.0);
            FinishActiveCountdown(NextSessionCountdownOutcome.Completed);
            return;
        }

        UpdateCountdownVisuals(elapsedMs / totalMs);
    }

    private void UpdateCountdownVisuals(double fraction)
    {
        var remainingFraction = 1.0 - Math.Clamp(fraction, 0.0, 1.0);
        var remainingSeconds = Math.Max(0, (int)Math.Ceiling(_countdownTotalSeconds * remainingFraction));

        TxtCountdownSeconds.Text = remainingSeconds.ToString();
        TxtCountdownHeader.Text = _countdownPrograms.Count > 0
            ? $"Запуск через {remainingSeconds} сек"
            : $"Напоминание через {remainingSeconds} сек";

        CountdownProgressBar.Width = Math.Max(0, PopupCardWidth * remainingFraction);
    }

    private void FinishActiveCountdown(NextSessionCountdownOutcome outcome)
    {
        _countdownTimer.Stop();
        _countdownStopwatch.Stop();
        _countdownCancelReg.Dispose();

        var tcs = _countdownTcs;
        _countdownTcs = null;
        _hasActiveCountdown = false;

        tcs?.TrySetResult(outcome);
        TransitionToBestIdleOrActiveMode();
    }

    private void OnCountdownRunNowClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        FinishActiveCountdown(NextSessionCountdownOutcome.RunNow);
    }

    private void OnCountdownCancelClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        FinishActiveCountdown(NextSessionCountdownOutcome.Cancelled);
    }

    private static string BuildProgramsSummary(IReadOnlyList<string> programNames)
    {
        if (programNames.Count == 0)
            return "Показ сохранённой заметки для сеанса";
        if (programNames.Count == 1)
            return $"Приложение: {programNames[0]}";
        if (programNames.Count <= 3)
            return $"Программы ({programNames.Count}): {string.Join(", ", programNames)}";
        return $"Программы ({programNames.Count}): {programNames[0]}, {programNames[1]} (+{programNames.Count - 2})";
    }

    #endregion

    #region Pointer, Expand & Drag-and-Drop Shelf

    private void OnWindowMouseEnter(object sender, MouseEventArgs e)
    {
        _isPointerInside = true;
        _autoCollapseTimer.Stop();

        if (_hasActiveNotification)
        {
            _notificationRemainingOnPause = _notificationEndUtc - DateTime.UtcNow;
            if (_notificationRemainingOnPause < TimeSpan.FromMilliseconds(400))
            {
                _notificationRemainingOnPause = TimeSpan.FromMilliseconds(400);
            }
            NotifProgressBar.BeginAnimation(WidthProperty, null);
        }

        if (_currentMode == IslandVisualMode.HiddenNotch)
        {
            TransitionToBestIdleOrActiveMode();
        }
        else if (!IsPopupMode(_currentMode))
        {
            IslandSprings.Scale(PillScale, 1.035, 0.28, 0.72);
        }

        IslandSprings.To(PillSheen, OpacityProperty, 0.85, 0.22, IslandSprings.Smooth);
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerInside = false;

        IslandSprings.To(PillSheen, OpacityProperty, 0.0, 0.36, IslandSprings.Smooth);
        if (!IsPopupMode(_currentMode))
        {
            IslandSprings.Scale(PillScale, 1.0, 0.32, 0.76);
        }

        if (_hasActiveNotification)
        {
            _notificationEndUtc = DateTime.UtcNow.Add(_notificationRemainingOnPause);
            AnimateNotifProgressBar(_notificationRemainingOnPause);
        }

        if (_isDrawerPinned && !_isDraggingOut && !_isDraggingOver)
        {
            _autoCollapseTimer.Stop();
            _autoCollapseTimer.Interval = TimeSpan.FromMilliseconds(850);
            _autoCollapseTimer.Start();
        }
        else if (_currentMode == IslandVisualMode.CompactIdle && _settings.AutoHideWhenIdle)
        {
            TransitionToBestIdleOrActiveMode();
        }
    }

    private void OnPillMouseMove(object sender, MouseEventArgs e)
    {
        if (PillContainer.ActualWidth < 1 || PillContainer.ActualHeight < 1) return;
        var pos = e.GetPosition(PillContainer);
        var focus = new Point(
            Math.Clamp(pos.X / PillContainer.ActualWidth, 0.0, 1.0),
            Math.Clamp(pos.Y / PillContainer.ActualHeight, 0.0, 1.0));
        PillSheenBrush.Center = focus;
        PillSheenBrush.GradientOrigin = focus;
    }

    private void OnPillMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) != null)
        {
            return;
        }

        if (!IsPopupMode(_currentMode))
        {
            IslandSprings.Scale(PillScale, 0.97, 0.16, 0.85);
        }
    }

    private void OnAutoCollapseTick(object? sender, EventArgs e)
    {
        _autoCollapseTimer.Stop();
        if (!_isPointerInside && !_isDraggingOut && !_isDraggingOver)
        {
            _isDrawerPinned = false;
            TransitionToBestIdleOrActiveMode();
        }
    }

    private void OnNotchMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) != null)
        {
            return;
        }

        if (_hasActiveNotification)
        {
            DismissActiveNotification();
            return;
        }

        if (_hasActiveCountdown)
        {
            return;
        }

        if (_isDrawerPinned)
        {
            _isDrawerPinned = false;
            _autoCollapseTimer.Stop();
        }
        else
        {
            if (HasActiveUserTimer && (_compactPreferTimer || !HasCompactMedia))
            {
                SelectTimerSubTab(pomodoro: !HasActiveClockTimer && HasActivePomoTimer);
                SelectTab(IslandTab.Timer, animate: false);
            }
            else if (HasCompactMedia)
            {
                SelectTab(IslandTab.Media, animate: false);
            }
            else if (_shelfService.Count > 0)
            {
                SelectTab(IslandTab.Files, animate: false);
            }

            _isDrawerPinned = true;
            _autoCollapseTimer.Stop();
        }

        TransitionToBestIdleOrActiveMode();
    }

    public void SetManuallyHidden(bool hidden)
    {
        RunOnUiThread(() =>
        {
            _isManuallyHidden = hidden;
            if (hidden)
            {
                _isDrawerPinned = false;
                _autoCollapseTimer.Stop();
                Visibility = Visibility.Collapsed;
            }
            else
            {
                _isHiddenByFullscreen = false;
                Visibility = Visibility.Visible;
                TransitionToBestIdleOrActiveMode();
            }
        });
    }

    private void OnHideIslandClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _module.SetHidden(true);
    }

    private void OnCollapseDrawerClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _isDrawerPinned = false;
        _autoCollapseTimer.Stop();
        TransitionToBestIdleOrActiveMode();
    }

    private void OnAddFromClipboardClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _module.AddClipboardToShelf();
    }

    private void OnClearShelfClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _shelfService.Clear();
    }

    private void OnCopyShelfItemClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: IslandShelfItem item })
        {
            try
            {
                if (item.IsFileOrFolder && !string.IsNullOrWhiteSpace(item.FilePath))
                {
                    var list = new StringCollection { item.FilePath };
                    Clipboard.SetFileDropList(list);
                }
                else if (!string.IsNullOrEmpty(item.TextContent))
                {
                    Clipboard.SetText(item.TextContent);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"[DynamicIsland] Copy shelf item failed: {ex.Message}");
            }
        }
    }

    private void OnRemoveShelfItemClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: IslandShelfItem item })
        {
            _shelfService.RemoveItem(item.Id);
        }
    }

    private void OnWindowDragEnter(object sender, DragEventArgs e)
    {
        _dragLeaveDebounceTimer.Stop();

        if (_isDraggingOut || !CanAcceptDrop(e.Data))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        EnsureVisibleOverFullscreen();
        if (!_isDraggingOver)
        {
            _modeBeforeDrag = _currentMode;
        }
        _isDraggingOver = true;
        _autoCollapseTimer.Stop();
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;

        if (_currentMode != IslandVisualMode.DropTarget)
        {
            TransitionToBestIdleOrActiveMode();
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        _dragLeaveDebounceTimer.Stop();

        if (_isDraggingOut || !CanAcceptDrop(e.Data))
        {
            e.Effects = DragDropEffects.None;
        }
        else
        {
            e.Effects = DragDropEffects.Copy;
        }
        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_isDraggingOver) return;

        // Небольшой дебаунс, чтобы перемещение между холмиком и карточкой не закрывало DropTarget
        _dragLeaveDebounceTimer.Stop();
        _dragLeaveDebounceTimer.Start();
    }

    private void OnDragLeaveDebounceTick(object? sender, EventArgs e)
    {
        _dragLeaveDebounceTimer.Stop();
        if (!_isDraggingOver) return;

        if (IsCursorInsideWindowRect())
        {
            return;
        }

        _isDraggingOver = false;
        TransitionToBestIdleOrActiveMode();
    }

    private bool IsCursorInsideWindowRect()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return false;
        if (!GetWindowRect(hwnd, out var rect)) return false;
        if (!GetCursorPos(out var pt)) return false;

        return pt.X >= rect.Left && pt.X <= rect.Right &&
               pt.Y >= rect.Top && pt.Y <= rect.Bottom;
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        _dragLeaveDebounceTimer.Stop();
        _isDraggingOver = false;
        e.Handled = true;

        if (_isDraggingOut) return;

        bool added = false;
        try
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
                e.Data.GetData(DataFormats.FileDrop) is string[] files &&
                files.Length > 0)
            {
                added = _shelfService.AddFiles(files) > 0;
            }
            else if (e.Data.GetDataPresent(DataFormats.UnicodeText) &&
                     e.Data.GetData(DataFormats.UnicodeText) is string unicodeText)
            {
                added = _shelfService.AddText(unicodeText);
            }
            else if (e.Data.GetDataPresent(DataFormats.Text) &&
                     e.Data.GetData(DataFormats.Text) is string plainText)
            {
                added = _shelfService.AddText(plainText);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"[DynamicIsland] Drop failed: {ex.Message}");
        }

        if (added)
        {
            _activeTab = IslandTab.Files;
            _isDrawerPinned = true;
            if (!_isPointerInside)
            {
                _autoCollapseTimer.Stop();
                _autoCollapseTimer.Interval = TimeSpan.FromMilliseconds(2200);
                _autoCollapseTimer.Start();
            }
        }
        else if (_modeBeforeDrag == IslandVisualMode.ExpandedDrawer)
        {
            _isDrawerPinned = true;
        }

        TransitionToBestIdleOrActiveMode();
    }

    private static bool CanAcceptDrop(IDataObject? data)
    {
        if (data == null) return false;
        return data.GetDataPresent(DataFormats.FileDrop) ||
               data.GetDataPresent(DataFormats.UnicodeText) ||
               data.GetDataPresent(DataFormats.Text);
    }

    private void OnShelfItemMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject src && FindAncestor<Button>(src) != null)
        {
            _pendingDragItem = null;
            return;
        }

        if (sender is FrameworkElement { DataContext: IslandShelfItem item })
        {
            _dragStartPoint = e.GetPosition(this);
            _pendingDragItem = item;
            _pendingDragAllFiles = false;
            _pendingDragAllText = false;
        }
    }

    private void OnShelfItemMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pendingDragItem == null || _isDraggingOut)
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var item = _pendingDragItem;
        _pendingDragItem = null;

        var dataObject = DynamicIslandShelfService.CreateDataObjectForItem(item);
        if (dataObject == null)
        {
            _shelfService.PruneMissingFiles();
            return;
        }

        ExecuteDragOut(
            (DependencyObject)sender,
            dataObject,
            item.IsFileOrFolder ? DragDropEffects.Copy | DragDropEffects.Move : DragDropEffects.Copy,
            removeItemId: _settings.RemoveShelfItemAfterDrag ? item.Id : null);
    }

    private void OnShelfItemMouseUp(object sender, MouseButtonEventArgs e)
    {
        _pendingDragItem = null;
    }

    private void OnDragAllFilesMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(this);
        _pendingDragItem = null;
        _pendingDragAllFiles = true;
        _pendingDragAllText = false;
    }

    private void OnDragAllFilesMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !_pendingDragAllFiles || _isDraggingOut) return;

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _pendingDragAllFiles = false;
        var dataObject = _shelfService.CreateDataObjectForAllFiles();
        if (dataObject != null)
        {
            ExecuteDragOut((DependencyObject)sender, dataObject, DragDropEffects.Copy | DragDropEffects.Move);
        }
    }

    private void OnDragAllTextMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(this);
        _pendingDragItem = null;
        _pendingDragAllFiles = false;
        _pendingDragAllText = true;
    }

    private void OnDragAllTextMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !_pendingDragAllText || _isDraggingOut) return;

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _pendingDragAllText = false;
        var dataObject = _shelfService.CreateDataObjectForAllText();
        if (dataObject != null)
        {
            ExecuteDragOut((DependencyObject)sender, dataObject, DragDropEffects.Copy);
        }
    }

    private void OnDragAllMouseUp(object sender, MouseButtonEventArgs e)
    {
        _pendingDragAllFiles = false;
        _pendingDragAllText = false;
    }

    private void ExecuteDragOut(DependencyObject source, DataObject dataObject, DragDropEffects allowedEffects, Guid? removeItemId = null)
    {
        _isDraggingOut = true;
        _autoCollapseTimer.Stop();

        try
        {
            var result = DragDrop.DoDragDrop(source, dataObject, allowedEffects);
            if (result != DragDropEffects.None && removeItemId.HasValue)
            {
                _shelfService.RemoveItem(removeItemId.Value);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"[DynamicIsland] DragOut failed: {ex.Message}");
        }
        finally
        {
            _isDraggingOut = false;
            _autoCollapseTimer.Interval = TimeSpan.FromMilliseconds(550);
            if (!_isPointerInside)
            {
                _autoCollapseTimer.Start();
            }
        }
    }

    #endregion

    #region Media Controls

    private async void OnMediaPrevClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await _mediaService.PreviousTrackAsync();
    }

    private async void OnMediaPlayPauseClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await _mediaService.TogglePlayPauseAsync();
    }

    private async void OnMediaNextClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await _mediaService.NextTrackAsync();
    }

    private void OnMediaArtworkClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _mediaService.TryActivateMediaAppWindow();
    }

    private void OnMediaSeekDragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        _isSeekDragging = true;
    }

    private async void OnMediaSeekDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _isSeekDragging = false;
        if (_mediaState.Duration > TimeSpan.Zero)
        {
            var target = TimeSpan.FromSeconds(_mediaState.Duration.TotalSeconds * MediaSeekSlider.Value);
            await _mediaService.SeekAsync(target);
        }
    }

    private void OnMediaSeekValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSeekSlider || _mediaState.Duration <= TimeSpan.Zero) return;
        var target = TimeSpan.FromSeconds(_mediaState.Duration.TotalSeconds * e.NewValue);
        TxtMediaPos.Text = FormatClock(target);
    }

    #endregion

    #region Positioning & Fullscreen Guard

    private void PositionCanvasWindow()
    {
        Width = CanvasWidth;
        Height = CanvasHeight;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return;

        var hMonitor = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMonitor, ref mi))
        {
            return;
        }

        var workArea = mi.rcWork;
        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        int physicalWidth = (int)Math.Round(CanvasWidth * scaleX);
        int topOffsetDip = Math.Clamp(_settings.TopMarginPx, 0, 24);
        int topMargin = (int)Math.Round(topOffsetDip * scaleY);

        int monitorWidth = workArea.Right - workArea.Left;
        int x = workArea.Left + Math.Max(0, (monitorWidth - physicalWidth) / 2);
        int y = workArea.Top + topMargin;

        SetWindowPos(hwnd, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private void OnFullscreenCheckTick(object? sender, EventArgs e)
    {
        if (_isClosing) return;

        if (_isManuallyHidden)
        {
            if (Visibility != Visibility.Collapsed)
            {
                Visibility = Visibility.Collapsed;
            }
            return;
        }

        if (!_settings.HideInFullscreen ||
            _hasActiveCountdown ||
            _hasActiveNotification ||
            _isDraggingOver ||
            _isDraggingOut ||
            _isDrawerPinned)
        {
            EnsureVisibleOverFullscreen();
            return;
        }

        bool isFullscreen = IsForegroundWindowFullscreenOnIslandMonitor();
        if (isFullscreen != _isHiddenByFullscreen)
        {
            _isHiddenByFullscreen = isFullscreen;
            Visibility = isFullscreen ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void EnsureVisibleOverFullscreen()
    {
        if (_isManuallyHidden) return;

        if (_isHiddenByFullscreen)
        {
            _isHiddenByFullscreen = false;
            Visibility = Visibility.Visible;
        }
    }

    private bool IsForegroundWindowFullscreenOnIslandMonitor()
    {
        var fgHwnd = GetForegroundWindow();
        if (fgHwnd == nint.Zero) return false;

        var myHwnd = new WindowInteropHelper(this).Handle;
        if (fgHwnd == myHwnd) return false;

        var cls = new StringBuilder(128);
        if (GetClassName(fgHwnd, cls, cls.Capacity) > 0)
        {
            var className = cls.ToString();
            if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            {
                return false;
            }
        }

        var islandMonitor = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
        var fgMonitor = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
        if (fgMonitor != islandMonitor) return false;

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(islandMonitor, ref mi)) return false;
        if (!GetWindowRect(fgHwnd, out var rect)) return false;

        return rect.Left <= mi.rcMonitor.Left &&
               rect.Top <= mi.rcMonitor.Top &&
               rect.Right >= mi.rcMonitor.Right &&
               rect.Bottom >= mi.rcMonitor.Bottom;
    }

    #endregion

    private void RunOnUiThread(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.BeginInvoke(action);
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T target) return target;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
