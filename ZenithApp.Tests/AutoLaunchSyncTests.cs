using System;
using System.Collections.Generic;
using System.IO;
using Xunit;
using ZenithApp.Core.Logging;
using ZenithApp.Core.Modules;
using ZenithApp.Core.Settings;
using ZenithApp.Core.Startup;
using ZenithApp.UI.ViewModels;

namespace ZenithApp.Tests;

public class MockAutoLaunchService : IAutoLaunchService
{
    private bool _enabled;
    public event Action<bool>? AutoLaunchChanged;

    public MockAutoLaunchService(bool initial = false)
    {
        _enabled = initial;
    }

    public bool IsAutoLaunchEnabled() => _enabled;

    public bool SetAutoLaunch(bool enable)
    {
        _enabled = enable;
        AutoLaunchChanged?.Invoke(enable);
        return true;
    }

    public void NotifyAutoLaunchChanged(bool enable)
    {
        _enabled = enable;
        AutoLaunchChanged?.Invoke(enable);
    }
}

public class AutoLaunchSyncTests
{
    [Fact]
    public void SettingsViewModel_InitializesFromRealAutoLaunchState_WhenSettingsJsonIsStale()
    {
        var logger = new TestLogger();
        var autoLaunch = new MockAutoLaunchService(initial: false); // Real system state: disabled in Windows
        var settingsService = new TestSettingsService();
        settingsService.Current.StartWithWindows = true; // Stale JSON says true

        var moduleManager = new ModuleManager(logger, settingsService, Array.Empty<IFeatureModule>());

        using var vm = new SettingsViewModel(
            settingsService,
            autoLaunch,
            moduleManager
        );

        // SettingsViewModel should reconcile and show the real system state
        Assert.False(vm.StartWithWindows);
        Assert.False(settingsService.Current.StartWithWindows);
    }

    [Fact]
    public void SettingsViewModel_AutoLaunchChanged_SynchronizesViewModelProperty()
    {
        var logger = new TestLogger();
        var autoLaunch = new MockAutoLaunchService(initial: false);
        var settingsService = new TestSettingsService();
        var moduleManager = new ModuleManager(logger, settingsService, Array.Empty<IFeatureModule>());

        using var vm = new SettingsViewModel(
            settingsService,
            autoLaunch,
            moduleManager
        );

        Assert.False(vm.StartWithWindows);

        // Simulate external change (e.g. from StartupManager or system)
        autoLaunch.SetAutoLaunch(true);

        Assert.True(vm.StartWithWindows);
    }

    [Fact]
    public void AutoLaunchService_WhenAlwaysAdminEnabled_UsesScheduledTaskGateway()
    {
        var logger = new TestLogger();
        var elevation = new MockElevationService { IsAlwaysAdmin = true, IsElevated = true };
        var gateway = new FakeScheduledTaskGateway();
        var service = new AutoLaunchService(logger, elevation, gateway);

        var ok = service.SetAutoLaunch(true);

        Assert.True(ok);
        Assert.True(gateway.HasTask("ZenithApp"));
        Assert.True(service.HasActiveScheduledTask());
        Assert.True(service.IsAutoLaunchEnabled());

        Assert.True(service.SetAutoLaunch(false));
        Assert.False(gateway.HasTask("ZenithApp"));
    }

    [Fact]
    public void SettingsViewModel_TogglingIsAlwaysRunAsAdmin_ReappliesAutoLaunchWhenEnabled()
    {
        var logger = new TestLogger();
        var autoLaunch = new CountingAutoLaunchService(initial: true);
        var elevation = new MockElevationService { IsAlwaysAdmin = false, IsElevated = false };
        var settingsService = new TestSettingsService();
        var moduleManager = new ModuleManager(logger, settingsService, Array.Empty<IFeatureModule>());

        using var vm = new SettingsViewModel(
            settingsService,
            autoLaunch,
            moduleManager,
            elevationService: elevation);

        Assert.True(vm.StartWithWindows);
        Assert.Equal(0, autoLaunch.SetAutoLaunchCallCount);

        vm.IsAlwaysRunAsAdmin = true;

        Assert.Equal(1, autoLaunch.SetAutoLaunchCallCount);
        Assert.True(autoLaunch.IsAutoLaunchEnabled());
    }

    [Fact]
    public void AutoLaunchService_BuildTaskXml_HasHighestRunLevelAndNoTimeout()
    {
        var xml = SchtasksGateway.BuildTaskXml("DOMAIN\\User", Environment.ProcessPath ?? "C:\\Windows\\notepad.exe", "--minimized");

        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml);
        Assert.True(AutoLaunchService.IsTaskXmlEnabledAndValid(xml, _ => true));
        Assert.False(AutoLaunchService.IsTaskXmlEnabledAndValid(xml.Replace("<Enabled>true</Enabled>", "<Enabled>false</Enabled>"), _ => true));
    }

    private sealed class FakeScheduledTaskGateway : IScheduledTaskGateway
    {
        private readonly Dictionary<string, string> _tasks = new(StringComparer.OrdinalIgnoreCase);

        public bool HasTask(string name) => _tasks.ContainsKey(name);

        public string? QueryTaskXml(string taskName)
        {
            return _tasks.TryGetValue(taskName, out var xml) ? xml : null;
        }

        public bool CreateElevatedLogonTask(string taskName, string exePath, string arguments, bool isCurrentlyElevated)
        {
            _tasks[taskName] = SchtasksGateway.BuildTaskXml("TEST\\User", exePath, arguments);
            return true;
        }

        public bool DeleteTask(string taskName, bool isCurrentlyElevated)
        {
            _tasks.Remove(taskName);
            return true;
        }
    }

    private sealed class CountingAutoLaunchService : IAutoLaunchService
    {
        private bool _enabled;
        public int SetAutoLaunchCallCount { get; private set; }
        public event Action<bool>? AutoLaunchChanged;

        public CountingAutoLaunchService(bool initial) => _enabled = initial;

        public bool IsAutoLaunchEnabled() => _enabled;

        public bool SetAutoLaunch(bool enable)
        {
            _enabled = enable;
            SetAutoLaunchCallCount++;
            AutoLaunchChanged?.Invoke(enable);
            return true;
        }

        public void NotifyAutoLaunchChanged(bool enable)
        {
            _enabled = enable;
            AutoLaunchChanged?.Invoke(enable);
        }
    }
}
