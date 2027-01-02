using System.Windows.Input;
using ZenithApp.Core.Hotkeys;
using ZenithApp.Core.Settings;
using ZenithApp.UI.Common;

namespace ZenithApp.Modules.Touchpad;

public sealed class TouchpadSettingsViewModel : ViewModelBase, IDisposable
{
    private readonly TouchpadModule _module;
    private readonly ISettingsService _settingsService;

    private string _hotkeyText = string.Empty;
    private string? _conflictMessage;
    private string _currentSensitivityText = string.Empty;
    private string _touchpadStatusText = string.Empty;
    private int _selectedSensitivityIndex;
    private bool _showNotificationOnChange;
    private bool _disposed;

    public TouchpadSettingsViewModel(TouchpadModule module, ISettingsService settingsService)
    {
        _module = module;
        _settingsService = settingsService;

        LoadFromSettings();
        RefreshStatus();

        _module.HotkeyStatusChanged += UpdateConflictMessage;
        _module.SensitivityChanged += OnModuleSensitivityChanged;
        UpdateConflictMessage();

        OpenPopupCommand = new RelayCommand(() => _module.OpenPopupWindow());
    }

    public ICommand OpenPopupCommand { get; }

    public string HotkeyText
    {
        get => _hotkeyText;
        private set => SetProperty(ref _hotkeyText, value);
    }

    public string? ConflictMessage
    {
        get => _conflictMessage;
        private set
        {
            if (SetProperty(ref _conflictMessage, value))
            {
                OnPropertyChanged(nameof(HasConflict));
            }
        }
    }

    public bool HasConflict => !string.IsNullOrEmpty(ConflictMessage);

    public string CurrentSensitivityText
    {
        get => _currentSensitivityText;
        private set => SetProperty(ref _currentSensitivityText, value);
    }

    public string TouchpadStatusText
    {
        get => _touchpadStatusText;
        private set => SetProperty(ref _touchpadStatusText, value);
    }

    public int SelectedSensitivityIndex
    {
        get => _selectedSensitivityIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, 3);
            if (SetProperty(ref _selectedSensitivityIndex, clamped))
            {
                var level = (TouchpadSensitivityLevel)clamped;
                _module.ApplySensitivity(level, out _);
                RefreshStatus();
            }
        }
    }

    public bool ShowNotificationOnChange
    {
        get => _showNotificationOnChange;
        set
        {
            if (SetProperty(ref _showNotificationOnChange, value))
            {
                _settingsService.Current.Touchpad.ShowNotificationOnChange = value;
                _settingsService.Save();
            }
        }
    }

    public void UpdateHotkey(KeyModifiers modifiers, Key key)
    {
        _module.UpdateHotkey(modifiers, key);
        HotkeyText = TouchpadModule.FormatHotkey(modifiers, key);
        UpdateConflictMessage();
    }

    public void RefreshStatus()
    {
        var status = _module.GetStatus();
        _selectedSensitivityIndex = (int)status.CurrentSensitivity;
        OnPropertyChanged(nameof(SelectedSensitivityIndex));

        CurrentSensitivityText = $"Текущая чувствительность: {TouchpadSensitivityService.GetDisplayName(status.CurrentSensitivity)}";

        if (!status.IsTouchpadPresent)
        {
            TouchpadStatusText = "Precision Touchpad не обнаружен на этом устройстве.";
        }
        else if (!status.IsTouchpadEnabled)
        {
            TouchpadStatusText = "Тачпад обнаружен, но отключён в параметрах Windows.";
        }
        else
        {
            TouchpadStatusText = status.UsesNativeApi
                ? "Precision Touchpad активен (мгновенное применение через Windows API)."
                : "Precision Touchpad активен (режим совместимости через реестр).";
        }
    }

    private void LoadFromSettings()
    {
        var settings = _settingsService.Current.Touchpad;
        HotkeyText = TouchpadModule.FormatHotkey(settings.HotkeyModifiers, settings.HotkeyKey);
        _showNotificationOnChange = settings.ShowNotificationOnChange;
        OnPropertyChanged(nameof(ShowNotificationOnChange));
    }

    private void UpdateConflictMessage()
    {
        ConflictMessage = _module.HotkeyError;
    }

    private void OnModuleSensitivityChanged(TouchpadSensitivityLevel level)
    {
        RefreshStatus();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _module.HotkeyStatusChanged -= UpdateConflictMessage;
        _module.SensitivityChanged -= OnModuleSensitivityChanged;
    }
}
