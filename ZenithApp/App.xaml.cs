using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using ZenithApp.Core.Hotkeys;
using ZenithApp.Core.Lifecycle;
using ZenithApp.Core.Logging;
using ZenithApp.Core.Modules;
using ZenithApp.Core.Settings;
using ZenithApp.Core.Startup;
using ZenithApp.Modules.DynamicIsland;
using ZenithApp.Modules.KeyRemap;
using ZenithApp.Modules.NextSession;
using ZenithApp.Modules.QuickLook;
using ZenithApp.Modules.Screenshot;
using ZenithApp.Modules.SmartLinks;
using ZenithApp.Modules.SnapZones;
using ZenithApp.Modules.StickyNotes;
using ZenithApp.Modules.Touchpad;
using ZenithApp.UI.Tray;
using ZenithApp.UI.ViewModels;
using ZenithApp.UI.Views;

namespace ZenithApp;

public partial class App : Application
{
    private IServiceProvider? _serviceProvider;
    private ISingleInstanceService? _singleInstanceService;
    private TrayIconService? _trayIconService;
    private SettingsWindow? _settingsWindow;
    private readonly object _windowLock = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Регистрация AppUserModelID для нативной интеграции с Центром уведомлений Windows (Action Center)
        try
        {
            SetCurrentProcessExplicitAppUserModelID(NotificationToast.AppUserModelId);
        }
        catch
        {
            // Не критично при запуске на неподдерживаемых платформах
        }

        // 1. Инициализация DI-контейнера
        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        var logger = _serviceProvider.GetRequiredService<IAppLogger>();
        logger.LogInfo("=== Приложение Zenith Utility запускается ===");

        // 2. Проверка Mutex (один экземпляр)
        _singleInstanceService = new SingleInstanceService("ZenithUtility", logger);
        if (!_singleInstanceService.IsFirstInstance)
        {
            logger.LogInfo("Обнаружен уже запущенный экземпляр приложения. Отправка сигнала активации и выход.");
            _singleInstanceService.NotifyFirstInstance();
            Shutdown(0);
            return;
        }

        // Прослушивание повторных запусков в фоне
        _singleInstanceService.StartListening(() =>
        {
            Dispatcher.Invoke(() =>
            {
                OpenSettingsWindow();
            });
        });

        // 3. Применение темы оформления
        var settingsService = _serviceProvider.GetRequiredService<ISettingsService>();
        SettingsViewModel.ApplyTheme(settingsService.Current.Theme);

        // Отслеживание динамического изменения темы в Windows
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // 4. Инициализация трея
        var clipboardOcrService = _serviceProvider.GetRequiredService<IClipboardOcrService>();
        var historyService = _serviceProvider.GetRequiredService<IOcrHistoryService>();
        var screenshotModule = _serviceProvider.GetRequiredService<ScreenshotModule>();
        var nextSessionModule = _serviceProvider.GetRequiredService<NextSessionModule>();
        var stickyNotesModule = _serviceProvider.GetRequiredService<StickyNotesModule>();
        var dynamicIslandModule = _serviceProvider.GetRequiredService<DynamicIslandModule>();
        _trayIconService = new TrayIconService(
            logger,
            openSettingsAction: () => Dispatcher.Invoke(OpenSettingsWindow),
            exitAction: () => Dispatcher.Invoke(ExitApplication),
            clipboardOcrService,
            historyService,
            resetSavedAreaAction: () => screenshotModule.ResetSavedArea(notifyUser: true),
            openNextSessionAction: () => Dispatcher.Invoke(() => nextSessionModule.OpenPlannerWindow()),
            createStickyNoteAction: () => Dispatcher.Invoke(() =>
            {
                if (!stickyNotesModule.IsEnabled)
                {
                    _ = _serviceProvider!.GetRequiredService<ModuleManager>().SetModuleStateAsync(StickyNotesModule.ModuleId, true);
                }
                stickyNotesModule.CreateNote();
            }),
            toggleStickyNotesAction: () => Dispatcher.Invoke(() =>
            {
                if (stickyNotesModule.IsEnabled)
                {
                    stickyNotesModule.ToggleAllVisibility();
                }
            }),
            toggleDynamicIslandAction: () => Dispatcher.Invoke(() =>
            {
                if (dynamicIslandModule.IsEnabled)
                {
                    dynamicIslandModule.ToggleHidden();
                }
            })
        );
        _trayIconService.Initialize();



        // 5. Инициализация модулей (выключенные модули не занимают ресурсы)
        var moduleManager = _serviceProvider.GetRequiredService<ModuleManager>();
        await moduleManager.InitializeModulesAsync();

        // Миграция автозапуска в Планировщик заданий, если включён режим администратора
        var elevationService = _serviceProvider.GetRequiredService<IElevationService>();
        var autoLaunchService = _serviceProvider.GetRequiredService<IAutoLaunchService>();
        if (elevationService.IsRunningAsAdministrator()
            && elevationService.IsAlwaysRunAsAdminEnabled()
            && autoLaunchService.IsAutoLaunchEnabled()
            && autoLaunchService is AutoLaunchService concreteAutoLaunch
            && !concreteAutoLaunch.HasActiveScheduledTask())
        {
            concreteAutoLaunch.SetAutoLaunch(true);
        }

        // 6. Если запуск НЕ тихий (без флага --minimized), открываем окно настроек
        var isMinimized = e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        if (!isMinimized)
        {
            OpenSettingsWindow();
        }

        // Сборка мусора после старта для достижения минимального Working Set памяти
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private void ConfigureServices(IServiceCollection services)
    {
        // Core Services
        services.AddSingleton<IAppLogger, FileLogger>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IAutoLaunchService, AutoLaunchService>();
        services.AddSingleton<IElevationService, ElevationService>();
        services.AddSingleton<IHotkeyService, HotkeyService>();
        services.AddSingleton<ZenithApp.Core.Input.IKeyboardHookService, ZenithApp.Core.Input.KeyboardHookService>();
        services.AddSingleton<IOcrHistoryService, OcrHistoryService>();
        services.AddSingleton<IClipboardOcrService, ClipboardOcrService>();

        // Feature Modules
        services.AddSingleton<ScreenshotModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<ScreenshotModule>());
        services.AddSingleton<SmartLinksModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<SmartLinksModule>());
        services.AddSingleton<ITextRecognizedHandler>(sp => sp.GetRequiredService<SmartLinksModule>());
        services.AddSingleton<KeyRemapModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<KeyRemapModule>());
        services.AddSingleton<QuickLookModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<QuickLookModule>());
        services.AddSingleton<SnapZonesModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<SnapZonesModule>());
        services.AddSingleton<ZenithApp.Modules.RadialSwitcher.RadialSwitcherModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<ZenithApp.Modules.RadialSwitcher.RadialSwitcherModule>());
        services.AddSingleton<DynamicIslandModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<DynamicIslandModule>());
        services.AddSingleton<INextSessionCountdownPresenter>(sp => sp.GetRequiredService<DynamicIslandModule>());
        services.AddSingleton<INextSessionProgramCatalogService, NextSessionProgramCatalogService>();
        services.AddSingleton<INextSessionLauncherService, NextSessionLauncherService>();
        services.AddSingleton<ISystemBootTimeProvider, SystemBootTimeProvider>();
        services.AddSingleton<NextSessionModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<NextSessionModule>());
        services.AddSingleton<IStickyNotesStorageService, StickyNotesStorageService>();
        services.AddSingleton<StickyNotesModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<StickyNotesModule>());
        services.AddSingleton<ITouchpadSensitivityService, TouchpadSensitivityService>();
        services.AddSingleton<TouchpadModule>();
        services.AddSingleton<IFeatureModule>(sp => sp.GetRequiredService<TouchpadModule>());

        // Module Manager
        services.AddSingleton<ModuleManager>();

        // UI ViewModels
        services.AddTransient<SettingsViewModel>();
    }

    public void OpenSettingsWindow()
    {
        lock (_windowLock)
        {
            if (_settingsWindow != null)
            {
                if (_settingsWindow.WindowState == WindowState.Minimized)
                {
                    _settingsWindow.WindowState = WindowState.Normal;
                }
                _settingsWindow.Activate();
                _settingsWindow.Focus();
                return;
            }

            var vm = _serviceProvider!.GetRequiredService<SettingsViewModel>();
            _settingsWindow = new SettingsWindow(vm);

            // Закрытие окна настроек не завершает приложение, а полностью выгружает окно из памяти
            _settingsWindow.Closed += (_, _) =>
            {
                vm.Dispose();
                lock (_windowLock)
                {
                    _settingsWindow = null;
                }

                // Агрессивное освобождение памяти после закрытия окна GUI
                GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                TrimProcessMemory();
            };

            _settingsWindow.Show();
            _settingsWindow.Activate();
        }
    }

    private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category is Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color)
        {
            Dispatcher.Invoke(() =>
            {
                var settingsService = _serviceProvider?.GetService<ISettingsService>();
                if (settingsService?.Current.Theme == ZenithApp.Core.Settings.AppThemeMode.System)
                {
                    SettingsViewModel.ApplyTheme(ZenithApp.Core.Settings.AppThemeMode.System);
                }
            });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        base.OnExit(e);
    }

    public void ExitApplication()
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;

        var logger = _serviceProvider?.GetService<IAppLogger>();
        logger?.LogInfo("Завершение работы приложения по запросу пользователя.");

        _serviceProvider?.GetService<StickyNotesModule>()?.FlushSave();
        _trayIconService?.Dispose();
        _singleInstanceService?.Dispose();

        if (_serviceProvider is IDisposable disposableProvider)
        {
            disposableProvider.Dispose();
        }

        Shutdown(0);
    }

    private static void TrimProcessMemory()
    {
        try
        {
            var proc = System.Diagnostics.Process.GetCurrentProcess();
            SetProcessWorkingSetSize(proc.Handle, -1, -1);
        }
        catch
        {
            // Optional win32 memory compaction
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string AppID);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr proc, int min, int max);
}
