using System.Diagnostics;
using System.Windows;
using AgyTools.Core.Services;
using AgyTools.Desktop.Views;

namespace AgyTools.Desktop.Pages;

public partial class SettingsPage : System.Windows.Controls.UserControl
{
    private readonly StateStore _store;
    private readonly SafeLogger _logger;
    private readonly Action _onPrefsChanged;
    private readonly Action<string> _setHostStatus;
    private readonly Func<Window?> _ownerWindow;
    private readonly bool _smoke;

    public SettingsPage(
        StateStore store, SafeLogger logger,
        Action onPrefsChanged, Action<string> setHostStatus, Func<Window?> ownerWindow, bool smoke = false)
    {
        InitializeComponent();
        _store = store;
        _logger = logger;
        _onPrefsChanged = onPrefsChanged;
        _setHostStatus = setHostStatus;
        _ownerWindow = ownerWindow;
        _smoke = smoke;
        Reload();
    }

    public void Reload()
    {
        var prefs = _store.ReadSnapshot().Preferences;
        StartupCheck.IsChecked = _smoke ? prefs.StartWithWindows : StartupRegistration.IsEnabled();
        TrayCheck.IsChecked = prefs.MinimizeToTray;
        AlertsCheck.IsChecked = prefs.QuotaAlertsEnabled;
        AutoRefreshCheck.IsChecked = prefs.AutoRefreshEnabled;
        SkipStarterAutoRefreshCheck.IsChecked = prefs.SkipStarterAutoRefresh;
        RefreshMinutesBox.Text = prefs.AutoRefreshMinutes.ToString();
        OrderFixedRadio.IsChecked = prefs.OrderMode != "current_first";
        OrderCurrentRadio.IsChecked = prefs.OrderMode == "current_first";
        DataDirText.Text = $"账号库目录：{_store.Paths.RootDirectory}";
        LogsDirText.Text = $"日志目录：{_logger.LogsDirectory}";
    }

    private void StartupCheck_OnClick(object sender, RoutedEventArgs e)
    {
        var enabled = StartupCheck.IsChecked == true;
        try
        {
            if (!_smoke) StartupRegistration.SetEnabled(enabled);
            _store.Mutate(doc => doc.Preferences.StartWithWindows = enabled);
            _setHostStatus(enabled ? "已开启开机自启。" : "已关闭开机自启。");
        }
        catch (Exception ex)
        {
            StartupCheck.IsChecked = !enabled;
            StyledDialogWindow.Show(_ownerWindow(), SafeLogger.Redact(ex.Message), "开机自启设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SavePrefs_OnClick(object sender, RoutedEventArgs e)
    {
        _store.Mutate(doc =>
        {
            doc.Preferences.MinimizeToTray = TrayCheck.IsChecked == true;
            doc.Preferences.QuotaAlertsEnabled = AlertsCheck.IsChecked == true;
            doc.Preferences.AutoRefreshEnabled = AutoRefreshCheck.IsChecked == true;
            doc.Preferences.SkipStarterAutoRefresh = SkipStarterAutoRefreshCheck.IsChecked == true;
            doc.Preferences.OrderMode = OrderCurrentRadio.IsChecked == true ? "current_first" : "fixed";
        });
        _onPrefsChanged();
        _setHostStatus("设置已保存。");
    }

    private void ApplyMinutes_OnClick(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(RefreshMinutesBox.Text.Trim(), out var mins) || mins is < 2 or > 60)
        {
            StyledDialogWindow.Show(_ownerWindow(), "请输入 2 到 60 之间的整数分钟数。", "无效周期", MessageBoxButton.OK, MessageBoxImage.Warning);
            Reload();
            return;
        }
        _store.Mutate(doc => doc.Preferences.AutoRefreshMinutes = mins);
        _onPrefsChanged();
        _setHostStatus($"刷新周期已更新为 {mins} 分钟。");
    }

    private void OpenData_OnClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_store.Paths.RootDirectory);
        try { Process.Start(new ProcessStartInfo(_store.Paths.RootDirectory) { UseShellExecute = true }); } catch { }
    }

    private void OpenLogs_OnClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_logger.LogsDirectory);
        try { Process.Start(new ProcessStartInfo(_logger.LogsDirectory) { UseShellExecute = true }); } catch { }
    }
}
