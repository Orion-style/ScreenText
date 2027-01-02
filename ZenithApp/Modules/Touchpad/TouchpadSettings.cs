using System.Windows.Input;
using ZenithApp.Core.Hotkeys;

namespace ZenithApp.Modules.Touchpad;

public sealed class TouchpadSettings
{
    public KeyModifiers HotkeyModifiers { get; set; } = KeyModifiers.Control | KeyModifiers.Alt;
    public Key HotkeyKey { get; set; } = Key.T;
    public bool ShowNotificationOnChange { get; set; } = true;
}
