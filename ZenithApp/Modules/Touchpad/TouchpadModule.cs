using System.Windows;
using System.Windows.Input;
using ZenithApp.Core.Hotkeys;
using ZenithApp.Core.Logging;
using ZenithApp.Core.Modules;
using ZenithApp.Core.Settings;
using ZenithApp.Modules.Screenshot;

namespace ZenithApp.Modules.Touchpad;

public sealed class TouchpadModule : BaseFeatureModule
{
    public const string ModuleId = "touchpad";
    public const string HotkeyId = "touchpad_sensitivity_popup";

    private readonly ISettingsService _settingsService;
    private readonly IHotkeyService _hotkeyService;
    private readonly ITouchpadSensitivityService _sensitivityService;
    private readonly object _windowLock = new();
    private TouchpadSensitivityWindow? _popupWindow;

    public TouchpadModule(
        IAppLogger logger,
        ISettingsService settingsService,
        IHotkeyService hotkeyService,
        ITouchpadSensitivityService sensitivityService) : base(logger)
    {
        _settingsService = settingsService;
        _hotkeyService = hotkeyService;
        _sensitivityService = sensitivityService;
    }

    public override string Id => ModuleId;
    public override string Name => "Тачпад";
    public override string Description => "Быстрое переключение чувствительности тачпада ноутбука по горячей клавише (для игр, печати и повседневной работы).";

    public TouchpadSettings Settings => _settingsService.Current.Touchpad;
    public string? HotkeyError { get; private set; }

    public event Action? HotkeyStatusChanged;
    public event Action<TouchpadSensitivityLevel>? SensitivityChanged;

    protected override Task OnEnableAsync()
    {
        RegisterHotkey();
        return Task.CompletedTask;
    }

    protected override Task OnDisableAsync()
    {
        UnregisterHotkey();
        ClosePopupWindow();
        return Task.CompletedTask;
    }

    public void RegisterHotkey()
    {
        UnregisterHotkey();

        var config = Settings;
        var success = _hotkeyService.RegisterHotkey(
            HotkeyId,
            config.HotkeyModifiers,
            config.HotkeyKey,
            () =>
            {
                if (Application.Current?.Dispatcher != null)
                {
                    Application.Current.Dispatcher.Invoke(TogglePopupWindow);
                }
                else
                {
                    TogglePopupWindow();
                }
            });

        HotkeyError = success
            ? null
            : $"Горячая клавиша {FormatHotkey(config.HotkeyModifiers, config.HotkeyKey)} уже занята другим приложением.";

        HotkeyStatusChanged?.Invoke();
    }

    public void UnregisterHotkey()
    {
        _hotkeyService.UnregisterHotkey(HotkeyId);
        HotkeyError = null;
        HotkeyStatusChanged?.Invoke();
    }

    public void UpdateHotkey(KeyModifiers modifiers, Key key)
    {
        Settings.HotkeyModifiers = modifiers;
        Settings.HotkeyKey = key;
        _settingsService.Save();

        if (IsEnabled)
        {
            RegisterHotkey();
        }
        else
        {
            HotkeyStatusChanged?.Invoke();
        }
    }

    public TouchpadStatus GetStatus() => _sensitivityService.GetStatus();

    public bool ApplySensitivity(TouchpadSensitivityLevel level, out string? errorMessage)
    {
        var success = _sensitivityService.SetSensitivity(level, out errorMessage);
        if (success)
        {
            SensitivityChanged?.Invoke(level);

            if (Settings.ShowNotificationOnChange)
            {
                var levelName = TouchpadSensitivityService.GetDisplayName(level);
                NotificationToast.Show(
                    $"Чувствительность тачпада: {levelName}",
                    "Тачпад",
                    ToastNotificationType.Success,
                    durationSeconds: 2);
            }
        }
        else if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            NotificationToast.Show(
                errorMessage,
                "Тачпад",
                ToastNotificationType.Error,
                durationSeconds: 3);
        }

        return success;
    }

    public void TogglePopupWindow()
    {
        lock (_windowLock)
        {
            if (_popupWindow != null && _popupWindow.IsVisible)
            {
                _popupWindow.Close();
                return;
            }
        }

        OpenPopupWindow();
    }

    public void OpenPopupWindow()
    {
        if (Application.Current == null) return;

        lock (_windowLock)
        {
            if (_popupWindow != null)
            {
                if (_popupWindow.WindowState == WindowState.Minimized)
                {
                    _popupWindow.WindowState = WindowState.Normal;
                }

                _popupWindow.RefreshStatus();
                _popupWindow.Show();
                _popupWindow.Activate();
                _popupWindow.Focus();
                return;
            }

            var window = new TouchpadSensitivityWindow(this);
            window.Closed += (_, _) =>
            {
                lock (_windowLock)
                {
                    if (ReferenceEquals(_popupWindow, window))
                    {
                        _popupWindow = null;
                    }
                }
            };

            _popupWindow = window;
            window.Show();
            window.Activate();
            window.Focus();
        }
    }

    public void ClosePopupWindow()
    {
        if (Application.Current?.Dispatcher != null && !Application.Current.Dispatcher.CheckAccess())
        {
            Application.Current.Dispatcher.Invoke(ClosePopupWindow);
            return;
        }

        lock (_windowLock)
        {
            _popupWindow?.Close();
            _popupWindow = null;
        }
    }

    public static string FormatHotkey(KeyModifiers modifiers, Key key)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(KeyModifiers.Win)) parts.Add("Win");
        parts.Add(key.ToString());
        return string.Join(" + ", parts);
    }
}
