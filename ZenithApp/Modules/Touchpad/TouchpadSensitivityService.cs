using System.Runtime.InteropServices;
using Microsoft.Win32;
using ZenithApp.Core.Logging;

namespace ZenithApp.Modules.Touchpad;

public enum TouchpadSensitivityLevel : uint
{
    MostSensitive = 0,
    HighSensitivity = 1,
    MediumSensitivity = 2,
    LowSensitivity = 3
}

public sealed record TouchpadStatus(
    bool IsTouchpadPresent,
    bool IsTouchpadEnabled,
    TouchpadSensitivityLevel CurrentSensitivity,
    bool UsesNativeApi);

public interface ITouchpadSensitivityService
{
    TouchpadStatus GetStatus();
    bool SetSensitivity(TouchpadSensitivityLevel level, out string? errorMessage);
}

public sealed class TouchpadSensitivityService : ITouchpadSensitivityService
{
    private const uint SPI_GETTOUCHPADPARAMETERS = 0x00AE;
    private const uint SPI_SETTOUCHPADPARAMETERS = 0x00AF;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;
    private const uint TOUCHPAD_PARAMETERS_VERSION_1 = 1;

    private const uint StatusTouchpadPresentBit = 1u << 0;
    private const uint StatusTouchpadEnabledBit = 1u << 3;

    private const string PrecisionTouchPadKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\PrecisionTouchPad";
    private const string PrecisionTouchPadStatusKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status";

    private const int WM_SETTINGCHANGE = 0x001A;
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    private readonly IAppLogger _logger;

    public TouchpadSensitivityService(IAppLogger logger)
    {
        _logger = logger;
    }

    public TouchpadStatus GetStatus()
    {
        var parameters = new TOUCHPAD_PARAMETERS_V1
        {
            VersionNumber = TOUCHPAD_PARAMETERS_VERSION_1
        };

        var size = (uint)Marshal.SizeOf<TOUCHPAD_PARAMETERS_V1>();
        if (SystemParametersInfo(SPI_GETTOUCHPADPARAMETERS, size, ref parameters, 0))
        {
            var isPresent = (parameters.StatusFlags & StatusTouchpadPresentBit) != 0;
            var isEnabled = (parameters.StatusFlags & StatusTouchpadEnabledBit) != 0;
            var level = NormalizeLevel(parameters.SensitivityLevel);
            return new TouchpadStatus(isPresent, isEnabled, level, UsesNativeApi: true);
        }

        // Fallback для Windows 10 и более ранних сборок Windows 11 (< 24H2)
        return GetStatusFromRegistry();
    }

    public bool SetSensitivity(TouchpadSensitivityLevel level, out string? errorMessage)
    {
        errorMessage = null;
        var parameters = new TOUCHPAD_PARAMETERS_V1
        {
            VersionNumber = TOUCHPAD_PARAMETERS_VERSION_1
        };

        var size = (uint)Marshal.SizeOf<TOUCHPAD_PARAMETERS_V1>();
        if (SystemParametersInfo(SPI_GETTOUCHPADPARAMETERS, size, ref parameters, 0))
        {
            parameters.SensitivityLevel = (uint)level;

            if (SystemParametersInfo(SPI_SETTOUCHPADPARAMETERS, size, ref parameters, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE))
            {
                _logger.LogInfo($"[Touchpad] Sensitivity set to {level} via SystemParametersInfo.");
                return true;
            }

            var err = Marshal.GetLastWin32Error();
            _logger.LogWarning($"[Touchpad] SPI_SETTOUCHPADPARAMETERS failed (Win32 error {err}). Falling back to registry.");
        }

        return SetSensitivityInRegistry(level, out errorMessage);
    }

    private TouchpadStatus GetStatusFromRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PrecisionTouchPadKeyPath, writable: false);
            if (key == null)
            {
                return new TouchpadStatus(false, false, TouchpadSensitivityLevel.MediumSensitivity, UsesNativeApi: false);
            }

            var rawThreshold = key.GetValue("AAPThreshold");
            var level = rawThreshold is int intVal
                ? NormalizeLevel((uint)intVal)
                : TouchpadSensitivityLevel.MediumSensitivity;

            bool isEnabled = true;
            using var statusKey = Registry.CurrentUser.OpenSubKey(PrecisionTouchPadStatusKeyPath, writable: false);
            if (statusKey?.GetValue("Enabled") is int enabledVal)
            {
                isEnabled = enabledVal != 0;
            }

            return new TouchpadStatus(IsTouchpadPresent: true, isEnabled, level, UsesNativeApi: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"[Touchpad] Failed to read PrecisionTouchPad registry key: {ex.Message}");
            return new TouchpadStatus(false, false, TouchpadSensitivityLevel.MediumSensitivity, UsesNativeApi: false);
        }
    }

    private bool SetSensitivityInRegistry(TouchpadSensitivityLevel level, out string? errorMessage)
    {
        errorMessage = null;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(PrecisionTouchPadKeyPath);
            if (key == null)
            {
                errorMessage = "Не удалось открыть раздел реестра PrecisionTouchPad.";
                return false;
            }

            key.SetValue("AAPThreshold", (int)level, RegistryValueKind.DWord);
            SendNotifyMessage(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "PrecisionTouchPad");
            _logger.LogInfo($"[Touchpad] AAPThreshold set to {(int)level} ({level}) via registry fallback.");
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"Ошибка сохранения настройки тачпада: {ex.Message}";
            _logger.LogError("[Touchpad] Failed to write AAPThreshold to registry.", ex);
            return false;
        }
    }

    private static TouchpadSensitivityLevel NormalizeLevel(uint rawValue)
    {
        return rawValue switch
        {
            0 => TouchpadSensitivityLevel.MostSensitive,
            1 => TouchpadSensitivityLevel.HighSensitivity,
            2 => TouchpadSensitivityLevel.MediumSensitivity,
            _ => TouchpadSensitivityLevel.LowSensitivity
        };
    }

    public static string GetDisplayName(TouchpadSensitivityLevel level) => level switch
    {
        TouchpadSensitivityLevel.MostSensitive => "Максимальная",
        TouchpadSensitivityLevel.HighSensitivity => "Высокая",
        TouchpadSensitivityLevel.MediumSensitivity => "Средняя",
        TouchpadSensitivityLevel.LowSensitivity => "Низкая",
        _ => "Средняя"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct TOUCHPAD_PARAMETERS_V1
    {
        public uint VersionNumber;
        public uint MaxSupportedContacts;
        public uint LegacyTouchpadFeatures;
        public uint StatusFlags;
        public uint UserFlags;
        public uint SensitivityLevel;
        public uint CursorSpeed;
        public uint FeedbackIntensity;
        public uint ClickForceSensitivity;
        public uint RightClickZoneWidth;
        public uint RightClickZoneHeight;
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(
        uint uiAction,
        uint uiParam,
        ref TOUCHPAD_PARAMETERS_V1 pvParam,
        uint fWinIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendNotifyMessage(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        string lParam);
}
