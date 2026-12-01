using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using AgyTools.Core.Models;
using AgyTools.Core.Services;
using AgyTools.Desktop.Pages;

namespace AgyTools.Desktop;

public partial class ShellWindow : Window
{
    private readonly StateStore _store;
    private readonly SafeLogger _logger;
    private readonly Action _exitApp;
    private readonly bool _smoke;
    private readonly Dictionary<string, FrameworkElement> _pages = new(StringComparer.Ordinal);
    private HostTray? _tray;
    private bool _exiting;

    public bool AllowClose { get; private set; }
    public string CurrentPage { get; private set; } = "accounts";
    public AccountsPage Accounts { get; }
    public UpdatesPage Updates { get; }
    public TelegramPage Telegram { get; }
    public SettingsPage Settings { get; }

    public ShellWindow(
        StateStore store, IAgyCliService cli, ProfileService profiles, TransferService transfer,
        UpdaterService updater, NotificationService notify, QueryInterval interval, SafeLogger logger,
        Action exitApp, bool smoke = false, UsageStatsService? usageStats = null)
    {
        InitializeComponent();
        _store = store;
        _logger = logger;
        _exitApp = exitApp;
        _smoke = smoke;

        Title = $"AGY 工具箱 v{AppConstants.Version}";
        VersionLabel.Text = $"v{AppConstants.Version} · 本机工具";

        var alerts = new QuotaAlertTracker();
        Accounts = new AccountsPage(store, cli, profiles, transfer, interval, logger, alerts,
            SetHostStatus, ShowToast, () => this, smoke, usageStats: usageStats);
        Updates = new UpdatesPage(store, cli, updater, logger, SetHostStatus, () => this, () => Accounts.IsBusy, smoke);
        Telegram = new TelegramPage(store, notify, SetHostStatus, () => this, smoke);
        Settings = new SettingsPage(store, logger, () => Accounts.ReloadFromStore(), SetHostStatus, () => this, smoke);

        AddPage("accounts", Accounts);
        AddPage("updates", Updates);
        AddPage("telegram", Telegram);
        AddPage("settings", Settings);

        RestoreWindowBounds();
        var prefs = store.ReadSnapshot().Preferences;
        SelectPage(string.IsNullOrEmpty(prefs.LastPage) ? "accounts" : prefs.LastPage, persist: false);

        Closing += OnClosing;
        IsVisibleChanged += (_, _) =>
        {
            if (_exiting || _smoke) return;
            if (IsVisible) Accounts.OnWindowShown();
            else Accounts.OnWindowHidden();
        };
    }

    private void AddPage(string key, FrameworkElement page)
    {
        _pages[key] = page;
        page.Visibility = Visibility.Collapsed;
        PagesHost.Children.Add(page);
    }

    private void RestoreWindowBounds()
    {
        if (_smoke) return;
        var p = _store.ReadSnapshot().Preferences;
        if (p.WindowWidth is >= 960 and <= 3840 && p.WindowHeight is >= 620 and <= 2160)
        {
            Width = p.WindowWidth.Value;
            Height = p.WindowHeight.Value;
        }
        if (p.WindowLeft.HasValue && p.WindowTop.HasValue)
        {
            var vw = SystemParameters.VirtualScreenWidth;
            var vh = SystemParameters.VirtualScreenHeight;
            var vl = SystemParameters.VirtualScreenLeft;
            var vt = SystemParameters.VirtualScreenTop;
            if (p.WindowLeft.Value >= vl - 100 && p.WindowLeft.Value + 120 <= vl + vw &&
                p.WindowTop.Value >= vt && p.WindowTop.Value + 80 <= vt + vh)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = p.WindowLeft.Value;
                Top = p.WindowTop.Value;
            }
        }
    }

    private void SaveWindowBounds()
    {
        if (_smoke || WindowState != WindowState.Normal) return;
        try
        {
            _store.Mutate(doc =>
            {
                doc.Preferences.WindowLeft = Left;
                doc.Preferences.WindowTop = Top;
                doc.Preferences.WindowWidth = Width;
                doc.Preferences.WindowHeight = Height;
            });
        }
        catch { }
    }

    public void AttachTray()
    {
        _tray = new HostTray(
            page => Dispatcher.Invoke(() => ShowPage(page)),
            () => Dispatcher.Invoke(() => _ = Accounts.RefreshRoundAsync(force: true, automatic: false)),
            () => Dispatcher.Invoke(_exitApp));
    }

    public Task InitializeAsync() => Accounts.InitializeAsync();

    public void SetHostStatus(string text)
    {
        if (Dispatcher.CheckAccess()) HostStatus.Text = text;
        else Dispatcher.BeginInvoke(() => HostStatus.Text = text);
    }

    public void ShowToast(string title, string message, bool warning) =>
        _tray?.ShowToast(title, message, warning);

    private void Navigation_OnChecked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton { Tag: string page } && _pages.Count > 0)
            SelectPage(page);
    }

    public void SelectPage(string page, bool persist = true)
    {
        if (!_pages.ContainsKey(page)) page = "accounts";
        CurrentPage = page;
        foreach (var (k, view) in _pages)
            view.Visibility = k == page ? Visibility.Visible : Visibility.Collapsed;
        var nav = page switch
        {
            "updates" => UpdatesNav,
            "telegram" => TelegramNav,
            "settings" => SettingsNav,
            _ => AccountsNav,
        };
        if (nav.IsChecked != true) nav.IsChecked = true;
        if (page == "updates") _ = Updates.OnActivatedAsync();
        else if (page == "telegram") Telegram.Reload();
        else if (page == "settings") Settings.Reload();
        else Accounts.ReloadFromStore();

        if (!_smoke && persist)
        {
            try { _store.Mutate(doc => doc.Preferences.LastPage = page); } catch { }
        }
    }

    public void ShowPage(string page = "")
    {
        if (_exiting) return;
        var modal = ComponentDispatcher.IsThreadModal
            ? OwnedWindows.OfType<Window>().LastOrDefault(w => w.IsVisible && w.IsEnabled)
            : null;
        if (modal is not null)
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            if (modal.WindowState == WindowState.Minimized) modal.WindowState = WindowState.Normal;
            modal.Activate();
            return;
        }
        if (!string.IsNullOrEmpty(page)) SelectPage(page);
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        e.Cancel = true;
        SaveWindowBounds();
        if (_store.ReadSnapshot().Preferences.MinimizeToTray && _tray is not null)
        {
            Hide();
            SetHostStatus("已最小化到系统托盘，双击托盘图标可恢复窗口。");
        }
        else
        {
            _exitApp();
        }
    }

    public void Stop()
    {
        if (_exiting) return;
        _exiting = true;
        SaveWindowBounds();
        Accounts.CancelOperations();
        _tray?.Dispose();
        _tray = null;
        AllowClose = true;
    }
}
