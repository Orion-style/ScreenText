namespace ZenithApp.Core.Settings;

public enum AppThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

public sealed class AppSettings
{
    public bool StartWithWindows { get; set; } = false;
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public Dictionary<string, bool> EnabledModules { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["screenshot"] = true,
        ["smart_links"] = true,
        ["radial_switcher"] = true,
        ["next_session"] = true,
        ["sticky_notes"] = true,
        ["dynamic_island"] = true
    };
    public ZenithApp.Modules.Screenshot.ScreenshotSettings Screenshot { get; set; } = new();
    public ZenithApp.Modules.SmartLinks.SmartLinksSettings SmartLinks { get; set; } = new();
    public ZenithApp.Modules.KeyRemap.KeyRemapSettings KeyRemap { get; set; } = new();
    public ZenithApp.Modules.QuickLook.QuickLookSettings QuickLook { get; set; } = new();
    public ZenithApp.Modules.SnapZones.SnapZonesSettings SnapZones { get; set; } = new();
    public ZenithApp.Modules.RadialSwitcher.RadialSwitcherSettings RadialSwitcher { get; set; } = new();
    public ZenithApp.Modules.NextSession.NextSessionSettings NextSession { get; set; } = new();
    public ZenithApp.Modules.StickyNotes.StickyNotesSettings StickyNotes { get; set; } = new();
    public ZenithApp.Modules.DynamicIsland.DynamicIslandSettings DynamicIsland { get; set; } = new();
    public ZenithApp.Modules.Touchpad.TouchpadSettings Touchpad { get; set; } = new();

    public bool IsModuleEnabled(string moduleId, bool defaultValue = false)
    {
        if (EnabledModules.TryGetValue(moduleId, out var enabled))
        {
            return enabled;
        }

        // По умолчанию базовые модули включены
        if (string.Equals(moduleId, "screenshot", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(moduleId, "smart_links", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(moduleId, "radial_switcher", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(moduleId, "next_session", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(moduleId, "sticky_notes", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(moduleId, "dynamic_island", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return defaultValue;
    }

    public void SetModuleEnabled(string moduleId, bool enabled)
    {
        EnabledModules[moduleId] = enabled;
    }
}
