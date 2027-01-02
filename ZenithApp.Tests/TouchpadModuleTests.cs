using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Input;
using Xunit;
using ZenithApp.Core.Hotkeys;
using ZenithApp.Core.Logging;
using ZenithApp.Core.Settings;
using ZenithApp.Modules.Touchpad;

namespace ZenithApp.Tests;

public class TouchpadModuleTests
{
    private sealed class FakeLogger : IAppLogger
    {
        public void Log(LogLevel level, string message, Exception? exception = null) { }
        public void LogInfo(string message) { }
        public void LogWarning(string message) { }
        public void LogError(string message, Exception? exception = null) { }
        public void LogDebug(string message) { }
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsDirectory => string.Empty;
        public string SettingsFilePath => string.Empty;
        public event Action<AppSettings>? SettingsChanged;
        public int SaveCount { get; private set; }
        public void Load() { }
        public void Save()
        {
            SaveCount++;
            SettingsChanged?.Invoke(Current);
        }
    }

    private sealed class FakeHotkeyService : IHotkeyService
    {
        public Dictionary<string, (KeyModifiers Modifiers, Key Key, Action Action)> Registered { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ShouldSucceed { get; set; } = true;

        public bool RegisterHotkey(string id, KeyModifiers modifiers, Key key, Action action)
        {
            if (!ShouldSucceed)
            {
                return false;
            }

            Registered[id] = (modifiers, key, action);
            return true;
        }

        public bool UnregisterHotkey(string id) => Registered.Remove(id);
        public void UnregisterAll() => Registered.Clear();
        public void Dispose() => UnregisterAll();
    }

    private sealed class FakeTouchpadSensitivityService : ITouchpadSensitivityService
    {
        public TouchpadStatus Status { get; set; } = new(
            IsTouchpadPresent: true,
            IsTouchpadEnabled: true,
            CurrentSensitivity: TouchpadSensitivityLevel.MediumSensitivity,
            UsesNativeApi: true);

        public bool ShouldSucceed { get; set; } = true;
        public string? ErrorToReturn { get; set; }
        public List<TouchpadSensitivityLevel> AppliedLevels { get; } = new();

        public TouchpadStatus GetStatus() => Status;

        public bool SetSensitivity(TouchpadSensitivityLevel level, out string? errorMessage)
        {
            if (!ShouldSucceed)
            {
                errorMessage = ErrorToReturn ?? "Failed";
                return false;
            }

            errorMessage = null;
            AppliedLevels.Add(level);
            Status = Status with { CurrentSensitivity = level };
            return true;
        }
    }

    [Fact]
    public async Task EnableAndDisable_RegistersAndUnregistersHotkey()
    {
        var hotkeys = new FakeHotkeyService();
        var settings = new FakeSettingsService();
        var sensitivity = new FakeTouchpadSensitivityService();
        using var module = new TouchpadModule(new FakeLogger(), settings, hotkeys, sensitivity);

        var enabled = await module.EnableAsync();
        Assert.True(enabled);
        Assert.True(hotkeys.Registered.ContainsKey(TouchpadModule.HotkeyId));
        Assert.Equal((KeyModifiers.Control | KeyModifiers.Alt, Key.T),
            (hotkeys.Registered[TouchpadModule.HotkeyId].Modifiers, hotkeys.Registered[TouchpadModule.HotkeyId].Key));
        Assert.Null(module.HotkeyError);

        await module.DisableAsync();
        Assert.False(hotkeys.Registered.ContainsKey(TouchpadModule.HotkeyId));
    }

    [Fact]
    public async Task UpdateHotkey_SavesAndReregistersWhenEnabled()
    {
        var hotkeys = new FakeHotkeyService();
        var settings = new FakeSettingsService();
        var sensitivity = new FakeTouchpadSensitivityService();
        using var module = new TouchpadModule(new FakeLogger(), settings, hotkeys, sensitivity);

        await module.EnableAsync();
        module.UpdateHotkey(KeyModifiers.Control | KeyModifiers.Shift, Key.F9);

        Assert.Equal(KeyModifiers.Control | KeyModifiers.Shift, settings.Current.Touchpad.HotkeyModifiers);
        Assert.Equal(Key.F9, settings.Current.Touchpad.HotkeyKey);
        Assert.Equal(1, settings.SaveCount);
        Assert.Equal((KeyModifiers.Control | KeyModifiers.Shift, Key.F9),
            (hotkeys.Registered[TouchpadModule.HotkeyId].Modifiers, hotkeys.Registered[TouchpadModule.HotkeyId].Key));
    }

    [Fact]
    public async Task RegisterHotkey_WhenConflict_SetsHotkeyError()
    {
        var hotkeys = new FakeHotkeyService { ShouldSucceed = false };
        var settings = new FakeSettingsService();
        var sensitivity = new FakeTouchpadSensitivityService();
        using var module = new TouchpadModule(new FakeLogger(), settings, hotkeys, sensitivity);

        await module.EnableAsync();

        Assert.NotNull(module.HotkeyError);
        Assert.Contains("Ctrl + Alt + T", module.HotkeyError);
    }

    [Fact]
    public void ApplySensitivity_UpdatesServiceAndRaisesEvent()
    {
        var hotkeys = new FakeHotkeyService();
        var settings = new FakeSettingsService();
        settings.Current.Touchpad.ShowNotificationOnChange = false;
        var sensitivity = new FakeTouchpadSensitivityService();
        using var module = new TouchpadModule(new FakeLogger(), settings, hotkeys, sensitivity);

        TouchpadSensitivityLevel? notifiedLevel = null;
        module.SensitivityChanged += lvl => notifiedLevel = lvl;

        var ok = module.ApplySensitivity(TouchpadSensitivityLevel.MostSensitive, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal(TouchpadSensitivityLevel.MostSensitive, notifiedLevel);
        Assert.Equal(new[] { TouchpadSensitivityLevel.MostSensitive }, sensitivity.AppliedLevels);
    }

    [Fact]
    public void SettingsViewModel_UpdatesSensitivityAndHotkey()
    {
        var hotkeys = new FakeHotkeyService();
        var settings = new FakeSettingsService();
        settings.Current.Touchpad.ShowNotificationOnChange = false;
        var sensitivity = new FakeTouchpadSensitivityService();
        using var module = new TouchpadModule(new FakeLogger(), settings, hotkeys, sensitivity);
        using var vm = new TouchpadSettingsViewModel(module, settings);

        Assert.Equal("Ctrl + Alt + T", vm.HotkeyText);
        Assert.Equal(2, vm.SelectedSensitivityIndex);

        vm.SelectedSensitivityIndex = 3; // LowSensitivity
        Assert.Equal(TouchpadSensitivityLevel.LowSensitivity, sensitivity.Status.CurrentSensitivity);
        Assert.Contains("Низкая", vm.CurrentSensitivityText);

        vm.UpdateHotkey(KeyModifiers.Alt, Key.P);
        Assert.Equal("Alt + P", vm.HotkeyText);

        vm.ShowNotificationOnChange = true;
        Assert.True(settings.Current.Touchpad.ShowNotificationOnChange);
    }

    [Fact]
    public void FormatHotkey_FormatsModifiersAndKey()
    {
        var formatted = TouchpadModule.FormatHotkey(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift, Key.G);
        Assert.Equal("Ctrl + Alt + Shift + G", formatted);
    }

    [Fact]
    public void IconSymbol_Laptop24_IsValidSymbolRegular()
    {
        Assert.True(Enum.TryParse<Wpf.Ui.Controls.SymbolRegular>("Laptop24", out _));
    }
}
