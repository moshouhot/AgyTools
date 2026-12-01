using System.Net.Http;
using System.Windows;
using AgyTools.Core.Services;
using AgyTools.Desktop.Views;

namespace AgyTools.Desktop;

public partial class App : System.Windows.Application
{
    private HostSingleInstance? _single;
    private SafeLogger? _logger;
    private HttpClient? _usageHttp;
    private ShellWindow? _window;
    private bool _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--smoke", StringComparer.Ordinal))
        {
            var idx = Array.IndexOf(e.Args, "--output");
            var output = idx >= 0 && idx + 1 < e.Args.Length
                ? e.Args[idx + 1]
                : Path.Combine(AppContext.BaseDirectory, "smoke");
            try
            {
                await ShellSmoke.RunAsync(output);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Directory.CreateDirectory(output);
                File.WriteAllText(Path.Combine(output, "failure.txt"), ex.ToString());
                Shutdown(1);
            }
            return;
        }

        string? stateDir = null;
        var dirIdx = Array.IndexOf(e.Args, "--state-dir");
        if (dirIdx >= 0 && dirIdx + 1 < e.Args.Length)
            stateDir = e.Args[dirIdx + 1];
        var startInTray = e.Args.Contains("--tray", StringComparer.Ordinal) || e.Args.Contains("--background", StringComparer.Ordinal);

        DispatcherUnhandledException += (_, err) =>
        {
            _logger?.Error("unhandled UI exception", err.Exception);
            err.Handled = true;
            StyledDialogWindow.Show(_window, SafeLogger.Redact(err.Exception.Message), "操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        };

        var paths = new AppPaths(stateDir);
        paths.EnsureDirectories();
        _single = new HostSingleInstance(paths.RootDirectory);
        if (!_single.IsPrimary)
        {
            if (!startInTray) _single.Signal();
            Shutdown(0);
            return;
        }

        try
        {
            _logger = new SafeLogger(paths.LogsDirectory);
            var store = new StateStore(paths);
            var cli = new AgyCliService();
            var slot = new WindowsCredentialSlot();
            var profiles = new ProfileService(store, cli, slot, _logger);
            try { profiles.RecoverStagedRemovals(); }
            catch (Exception ex) { _logger.Warn($"staged profile recovery skipped: {ex.Message}"); }
            try { LegacyPythonMigrationService.MigrateIfNeeded(store, profiles, _logger); }
            catch (Exception ex) { _logger.Warn($"legacy migration skipped: {ex.Message}"); }
            if (store.ReadSnapshot().Preferences.StartWithWindows)
            {
                try { StartupRegistration.SetEnabled(true); }
                catch (Exception ex) { _logger.Warn($"startup sync skipped: {ex.Message}"); }
            }
            var transfer = new TransferService(store, profiles);
            var updater = new UpdaterService(store, cli, _logger);
            var notify = new NotificationService(store);
            var interval = new QueryInterval(store);
            _usageHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var usageStats = new UsageStatsService(paths, _logger, httpClient: _usageHttp);

            _window = new ShellWindow(store, cli, profiles, transfer, updater, notify, interval, _logger, ExitApplication, usageStats: usageStats);
            MainWindow = _window;
            _window.AttachTray();
            _single.Listen(Dispatcher, () => _window.ShowPage());
            if (!startInTray) _window.Show();
            await _window.InitializeAsync();
        }
        catch (Exception ex)
        {
            _logger?.Error("desktop startup failed", ex);
            StyledDialogWindow.Show(null, SafeLogger.Redact(ex.Message), "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            ExitApplication();
        }
    }

    private void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        _window?.Stop();
        _window?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _usageHttp?.Dispose();
        _logger?.Dispose();
        _single?.Dispose();
        base.OnExit(e);
    }
}
