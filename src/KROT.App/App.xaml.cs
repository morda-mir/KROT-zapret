using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using KROT.App.Services;
using KROT.App.ViewModels;
using KROT.Core.Models;
using KROT.Infrastructure.Logging;
using KROT.Infrastructure.Storage;
using KROT.Infrastructure.Updates;
using KROT.Localization;

namespace KROT.App;

public partial class App
{
    private const string SingleInstanceMutexName = "Local\\KROT-zapret-GUI-v1";
    private const string ActivateEventName = "Local\\KROT-zapret-GUI-activate-v1";
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateRegistration;
    private MainWindowViewModel? _viewModel;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var ownsMutex);
        if (!ownsMutex)
        {
            try
            {
                using var activateEvent =
                    EventWaitHandle.OpenExisting(ActivateEventName);
                activateEvent.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // The first process is still starting.
            }

            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(
            false,
            EventResetMode.AutoReset,
            ActivateEventName);
        _activateRegistration = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (MainWindow is MainWindow window)
                {
                    window.RestoreFromTray();
                }
            })),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        var log = new RotatingFileLogService(detailed: false);
        try
        {
            var settingsStore = new AtomicJsonSettingsStore();
            var isFirstRun = !File.Exists(AppPaths.SettingsFile);
            var settings = await settingsStore.LoadAsync(CancellationToken.None);
            if (isFirstRun)
            {
                settings.Language = CultureInfo.CurrentUICulture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase)
                    ? "ru"
                    : "en";
                await settingsStore.SaveAsync(settings, CancellationToken.None);
            }

            var localization = new DictionaryLocalizationService(settings.Language);
            log.Detailed = settings.DetailedLogs;
            var autoStart = new RegistryAutoStartManager();
            var demoMode = Array.Exists(
                e.Args,
                argument => string.Equals(
                    argument,
                    "--demo",
                    StringComparison.OrdinalIgnoreCase));
            var serviceClient = demoMode
                ? (KROT.Core.Contracts.IServiceClient)new FakeServiceClient()
                : new NamedPipeServiceClient();
            var autoStartLaunch = Array.Exists(
                e.Args,
                argument => string.Equals(
                    argument,
                    "--autostart",
                    StringComparison.OrdinalIgnoreCase));
            var afterUpdateLaunch = Array.Exists(e.Args, argument => string.Equals(
                argument, "--after-update", StringComparison.OrdinalIgnoreCase));
            _viewModel = new MainWindowViewModel(
                settings,
                settingsStore,
                localization,
                serviceClient,
                autoStart,
                new GitHubReleaseUpdateService(),
                log);

            var window = new MainWindow(_viewModel);
            MainWindow = window;
            window.Show();
            if (autoStartLaunch)
            {
                window.WindowState = WindowState.Minimized;
            }

            if (autoStartLaunch || afterUpdateLaunch)
            {
                await _viewModel.RestoreRuntimeIfNeededAsync(afterUpdateLaunch);
            }
        }
        catch (Exception ex)
        {
            log.Error("app.start.failed", "KROT GUI failed to start.", ex);
            var isRussian = CultureInfo.CurrentUICulture.Name.StartsWith(
                "ru",
                StringComparison.OrdinalIgnoreCase);
            MessageBox.Show(
                isRussian
                    ? "KROT не удалось запустить. Подробности записаны в журнал."
                    : "KROT could not start. Details were written to the log.",
                "KROT zapret",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _viewModel?.Dispose();
        _activateRegistration?.Unregister(null);
        _activateEvent?.Dispose();
        if (_singleInstanceMutex != null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // This process did not own the mutex.
            }

            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
