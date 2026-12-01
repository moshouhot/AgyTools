using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AgyTools.Core.Models;
using AgyTools.Core.Services;
using AgyTools.Desktop.Views;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using WpfButton = System.Windows.Controls.Button;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfOpenFileDialog = Microsoft.Win32.OpenFileDialog;
using WpfSaveFileDialog = Microsoft.Win32.SaveFileDialog;
using WpfSeparator = System.Windows.Controls.Separator;

namespace AgyTools.Desktop.Pages;

public sealed class BucketItemVm
{
    public string Name { get; init; } = "";
    public string AmountText { get; init; } = "";
    public double PercentValue { get; init; }
    public bool ShowBar { get; init; }
    public MediaBrush ValueBrush { get; init; } = UiFormatting.BrushInk;
    public MediaBrush BarBrush { get; init; } = UiFormatting.BrushHealthy;
    public string ResetText { get; init; } = "";
}

public sealed class AccountCardVm : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Email { get; init; } = "";
    public string TitleText { get; init; } = "";
    public string SubtitleText { get; init; } = "";
    public bool HasSubtitle => !string.IsNullOrEmpty(SubtitleText);
    public string PlanBadgeText { get; init; } = "";
    public string PlanTooltip { get; init; } = "";
    public bool HasPlanBadge => !string.IsNullOrEmpty(PlanBadgeText);
    public MediaBrush PlanBadgeBg { get; init; } = new SolidColorBrush(MediaColor.FromRgb(0xF2, 0xF4, 0xF7));
    public MediaBrush PlanBadgeFg { get; init; } = UiFormatting.BrushMuted;
    public bool IsCurrent { get; init; }
    public bool HasProfile { get; init; }
    public bool HasPreviousProfile { get; init; }
    public string StatusBadge { get; init; } = "";
    public MediaBrush StatusBgBrush { get; init; } = new SolidColorBrush(MediaColor.FromRgb(0xF2, 0xF4, 0xF7));
    public MediaBrush StatusFgBrush { get; init; } = UiFormatting.BrushMuted;
    public MediaBrush CardBorderBrush { get; init; } = new SolidColorBrush(MediaColor.FromRgb(0xE4, 0xE7, 0xEC));
    public List<BucketItemVm> Buckets { get; init; } = [];
    public bool HasQuota => Buckets.Count > 0;
    public bool NoQuota => Buckets.Count == 0;
    public bool HasExtraBuckets { get; init; }
    public string ExtraBucketsHint { get; init; } = "";
    public string? CapturedAtIso { get; init; }
    public DateTimeOffset? NextDueUtc { get; init; }
    public bool CanAutoRefresh { get; init; }
    public bool IsRefreshing { get; init; }
    public bool WaitingGap { get; init; }
    private string _updatedText = "";
    public string UpdatedText
    {
        get => _updatedText;
        set
        {
            if (_updatedText == value) return;
            _updatedText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdatedText)));
        }
    }
    public string ValueEstimateText { get; init; } = "";
    public string ValueEstimateTooltip { get; init; } = "";
    public bool HasValueEstimate => !string.IsNullOrEmpty(ValueEstimateText);
    public MediaBrush ValueEstimateBrush { get; init; } = UiFormatting.BrushMuted;
    public FontWeight ValueEstimateFontWeight { get; init; } = FontWeights.Normal;
    public string? ErrorText { get; init; }
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool HasVerificationUrl { get; init; }
    public bool ShowRetryButton { get; init; }
    public string RetryLabel { get; init; } = "重试";
    public bool CanRefreshCard { get; init; }
    public string PrimaryActionLabel { get; init; } = "";
    public bool ShowPrimaryAction { get; init; }
    public bool CanPrimaryAction { get; init; }
    public bool NotBusy { get; init; }

    public void RefreshTimeDisplay(TimeSpan cacheLifetime, bool autoRefreshEnabled)
    {
        UpdatedText = UiFormatting.FormatRefreshStatus(
            CapturedAtIso, cacheLifetime, autoRefreshEnabled, CanAutoRefresh, IsRefreshing, WaitingGap, NextDueUtc);
    }
}

public partial class AccountsPage : System.Windows.Controls.UserControl
{
    private readonly StateStore _store;
    private readonly IAgyCliService _cli;
    private readonly ProfileService _profiles;
    private readonly TransferService _transfer;
    private readonly QueryInterval _interval;
    private readonly SafeLogger _logger;
    private readonly QuotaAlertTracker _alerts;
    private readonly ProcessRuntimeService _processRuntime;
    private readonly UsageStatsService _usageStats;
    private readonly Action<string> _setHostStatus;
    private readonly Action<string, string, bool> _showToast;
    private readonly Func<Window?> _ownerWindow;
    private readonly bool _smoke;

    private readonly Dictionary<string, string> _cardErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _cardVerifyUrls = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Email, string Code)> _eligibilityShown = new();

    private QueryObservation? _defaultObservation;
    private string? _backgroundError;
    private string? _cliVersion;
    private bool _busy;
    private bool _batchActive;
    private bool _refreshActive;
    private bool _preempting;
    private bool _confirmingSwitch;
    private Task? _refreshTask;
    private string? _activeRefreshingEmail;
    private bool _waitingGap;
    private DateTimeOffset? _waitUntilUtc;
    private CancellationTokenSource? _opCts;
    private readonly DispatcherTimer _autoTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private List<AccountCardVm> _currentCards = [];
    private int _consecutiveFailures;
    private DateTimeOffset _nextAutoDue = DateTimeOffset.MaxValue;
    private bool _quotaValueRecalcRunning;
    private bool _quotaValueRecalcPending;

    public bool IsBusy => _busy;
    private bool CanStartUserAction => (!_busy || _refreshActive) && !_preempting && !_confirmingSwitch;

    public AccountsPage(
        StateStore store, IAgyCliService cli, ProfileService profiles, TransferService transfer,
        QueryInterval interval, SafeLogger logger, QuotaAlertTracker alerts,
        Action<string> setHostStatus, Action<string, string, bool> showToast,
        Func<Window?> ownerWindow, bool smoke = false, ProcessRuntimeService? processRuntime = null,
        UsageStatsService? usageStats = null)
    {
        InitializeComponent();
        _store = store;
        _cli = cli;
        _profiles = profiles;
        _transfer = transfer;
        _interval = interval;
        _logger = logger;
        _alerts = alerts;
        _processRuntime = processRuntime ?? new ProcessRuntimeService(logger);
        _usageStats = usageStats ?? new UsageStatsService(store.Paths, logger);
        _setHostStatus = setHostStatus;
        _showToast = showToast;
        _ownerWindow = ownerWindow;
        _smoke = smoke;

        foreach (var acc in _store.ListAccounts())
            _alerts.SeedSnapshot(acc.Email, acc.Snapshot);

        _autoTimer.Tick += async (_, _) => await OnAutoTickAsync();
        RenderView();
    }

    public async Task InitializeAsync()
    {
        try
        {
            var normalized = _profiles.NormalizeStoredProfilesToPlaintext();
            if (normalized > 0) _logger.Info($"converted {normalized} legacy DPAPI profiles to raw plaintext JSON");
        }
        catch (Exception ex) { _logger.Warn($"profile normalization skipped: {ex.Message}"); }

        RenderView();
        if (_smoke) return;
        ScheduleQuotaValueRecalc();

        // Probe local CLI version without triggering quota queries
        try
        {
            var cliPath = _store.ReadSnapshot().Preferences.SelectedCliPath;
            var probe = await _cli.ProbeAsync(cliPath);
            _cliVersion = probe.Version;
            RenderView();
        }
        catch { }

        _autoTimer.Start();

        // Shared auto-refresh gate (P2-02): respects AutoRefreshEnabled AND window visibility (--tray).
        var prefs = _store.ReadSnapshot().Preferences;
        var (winVisible, winMinimized) = GetWindowVisibility();
        if (AutoRefreshPolicy.ShouldStartAutomaticRefresh(
                prefs.AutoRefreshEnabled, winVisible, winMinimized, _busy, HasAnyExpiredCache()))
        {
            await RefreshRoundAsync(force: false, automatic: true);
        }
        else
        {
            ScheduleFromCache();
            RenderView();
            _setHostStatus(!prefs.AutoRefreshEnabled
                ? "自动刷新已关闭 · 点击「刷新额度」手动更新"
                : (!winVisible || winMinimized)
                    ? "托盘驻留中 · 打开窗口后自动更新过期缓存"
                    : "已就绪 · 已显示本地缓存，过期后自动刷新");
        }
    }

    private (bool Visible, bool Minimized) GetWindowVisibility()
    {
        var win = _ownerWindow();
        if (win is null) return (false, false);
        return (win.IsVisible, win.WindowState == WindowState.Minimized);
    }

    public void CancelOperations()
    {
        _autoTimer.Stop();
        try { _opCts?.Cancel(); } catch { }
    }

    public void OnWindowShown()
    {
        if (_smoke) return;
        var prefs = _store.ReadSnapshot().Preferences;
        var (winVisible, winMinimized) = GetWindowVisibility();
        if (AutoRefreshPolicy.ShouldStartAutomaticRefresh(
                prefs.AutoRefreshEnabled, winVisible, winMinimized, _busy, HasAnyExpiredCache(),
                isDue: true, consecutiveFailures: _consecutiveFailures, allowRetryOnFailure: false))
        {
            _ = RefreshRoundAsync(force: false, automatic: true);
        }
    }

    public void OnWindowHidden()
    {
        if (_batchActive)
            try { _opCts?.Cancel(); } catch { }
    }

    public void ReloadFromStore()
    {
        if (!_busy) ScheduleFromCache();
        RenderView();
    }

    private TimeSpan CacheLifetime()
    {
        var mins = Math.Clamp(_store.ReadSnapshot().Preferences.AutoRefreshMinutes, 2, 60);
        return TimeSpan.FromMinutes(mins);
    }

    private bool IsSnapshotFresh(QuotaSnapshot? snap, DateTimeOffset now, TimeSpan lifetime) =>
        QuotaCachePolicy.IsSnapshotFresh(snap, now, lifetime);

    private bool IsDefaultCacheFresh(StoreDocument doc, DateTimeOffset now, TimeSpan lifetime)
    {
        var last = doc.LastDefaultObservation;
        if (last is null || string.IsNullOrWhiteSpace(last.CapturedAt)) return false;
        if (!DateTimeOffset.TryParse(last.CapturedAt, out var captured)) return false;
        if ((now - captured) >= lifetime) return false;
        var acc = doc.Accounts.FirstOrDefault(a => a.Email.Equals(last.Email, StringComparison.OrdinalIgnoreCase));
        return acc is not null && doc.Profiles.ContainsKey(last.Email) && IsSnapshotFresh(acc.Snapshot, now, lifetime);
    }

    private bool HasAnyExpiredCache()
    {
        var doc = _store.ReadSnapshot();
        var now = DateTimeOffset.UtcNow;
        var lifetime = CacheLifetime();
        if (doc.Accounts.Count == 0) return true;
        if (!IsDefaultCacheFresh(doc, now, lifetime)) return true;
        foreach (var acc in doc.Accounts)
        {
            if (!doc.Profiles.ContainsKey(acc.Email)) continue;
            if (_cardErrors.TryGetValue(acc.Email, out var code) && code is "usage_verification_required" or "usage_ineligible")
                continue;
            if (!IsSnapshotFresh(acc.Snapshot, now, lifetime)) return true;
        }
        return false;
    }

    private void ScheduleFromCache()
    {
        var doc = _store.ReadSnapshot();
        var lifetime = CacheLifetime();
        var now = DateTimeOffset.UtcNow;
        var earliestDue = now + lifetime;
        var anyTracked = false;
        foreach (var acc in doc.Accounts)
        {
            var canAuto = doc.Profiles.ContainsKey(acc.Email) ||
                          (doc.LastDefaultObservation?.Email.Equals(acc.Email, StringComparison.OrdinalIgnoreCase) == true);
            if (!canAuto) continue;
            if (_cardErrors.TryGetValue(acc.Email, out var code) && code is "usage_verification_required" or "usage_ineligible")
                continue;
            var due = QuotaCachePolicy.GetSnapshotDueUtc(acc.Snapshot, lifetime);
            if (due.HasValue)
            {
                anyTracked = true;
                if (due.Value < earliestDue) earliestDue = due.Value;
            }
        }
        if (!anyTracked)
        {
            _nextAutoDue = now + lifetime;
            return;
        }
        _nextAutoDue = earliestDue < now.AddSeconds(5) ? now.AddSeconds(5) : earliestDue;
    }

    private void UpdateScheduleStatusText(AppPreferences prefs)
    {
        if (_busy)
        {
            ScheduleStatusText.Text = _waitingGap ? "排队等待中…" : "正在刷新…";
            return;
        }
        if (!prefs.AutoRefreshEnabled)
        {
            ScheduleStatusText.Text = "自动刷新已关闭";
            return;
        }
        if (_nextAutoDue < DateTimeOffset.MaxValue)
        {
            var rem = _nextAutoDue - DateTimeOffset.UtcNow;
            ScheduleStatusText.Text = rem <= TimeSpan.Zero
                ? "即将自动更新"
                : $"距下次自动更新 {UiFormatting.FormatMinuteSecond(rem)}";
        }
        else
        {
            ScheduleStatusText.Text = $"每 {prefs.AutoRefreshMinutes} 分钟自动更新";
        }
    }

    private async Task OnAutoTickAsync()
    {
        if (_smoke) return;
        var (winVisible, winMinimized) = GetWindowVisibility();
        if (!winVisible || winMinimized) return;

        var prefs = _store.ReadSnapshot().Preferences;
        var lifetime = TimeSpan.FromMinutes(Math.Clamp(prefs.AutoRefreshMinutes, 2, 60));
        foreach (var card in _currentCards)
            card.RefreshTimeDisplay(lifetime, prefs.AutoRefreshEnabled);
        UpdateScheduleStatusText(prefs);
        if (_busy && _waitingGap && _waitUntilUtc.HasValue)
        {
            var remSec = Math.Max(1, (int)Math.Ceiling((_waitUntilUtc.Value - DateTimeOffset.UtcNow).TotalSeconds));
            _setHostStatus($"等待 {remSec} 秒后刷新 {(_activeRefreshingEmail ?? "默认账号")}…");
        }

        if (!AutoRefreshPolicy.ShouldStartAutomaticRefresh(
                prefs.AutoRefreshEnabled, winVisible, winMinimized, _busy,
                hasExpiredCache: true, isDue: DateTimeOffset.UtcNow >= _nextAutoDue))
        {
            return;
        }
        if (HasAnyExpiredCache())
            await RefreshRoundAsync(force: false, automatic: true);
        else
            ScheduleFromCache();
    }

    private void ScheduleNextRound(bool hadFailure, bool rateLimited = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (rateLimited)
        {
            _consecutiveFailures = Math.Max(_consecutiveFailures + 1, 2);
            _nextAutoDue = now.AddMinutes(5);
        }
        else if (hadFailure)
        {
            _consecutiveFailures++;
            var backoffSec = _consecutiveFailures switch { 1 => 60, 2 => 300, _ => 900 };
            _nextAutoDue = now.AddSeconds(backoffSec);
        }
        else
        {
            _consecutiveFailures = 0;
            ScheduleFromCache();
        }
    }

    public void RenderView()
    {
        var doc = _store.ReadSnapshot();
        var prefs = doc.Preferences;
        var accounts = _store.ListAccounts();
        var profMap = _profiles.ListProfilesWithPreviousFlag();
        var recovery = _profiles.InspectRecovery();

        // Resolve current default email (live observation preferred, fallback to recent observation)
        var confirmedEmail = _defaultObservation?.Email;
        var lastDefault = doc.LastDefaultObservation;
        var currentEmail = confirmedEmail ?? lastDefault?.Email;

        if (!string.IsNullOrEmpty(confirmedEmail))
        {
            DefaultEmailText.Text = confirmedEmail;
            if (!string.IsNullOrEmpty(prefs.IntendedEmail) &&
                !prefs.IntendedEmail.Equals(confirmedEmail, StringComparison.OrdinalIgnoreCase))
            {
                DefaultNoteText.Text = $"上次切换到 {prefs.IntendedEmail}，当前已变为 {confirmedEmail}（已有终端自动刷新或外部换号可能导致变化）。";
                DefaultNoteText.Visibility = Visibility.Visible;
            }
            else if (_defaultObservation?.QuotaReady == true)
            {
                DefaultNoteText.Text = $"{UiFormatting.LocalTime(_defaultObservation.Snapshot.CapturedAt)} 已刷新";
                DefaultNoteText.Visibility = Visibility.Visible;
            }
            else
            {
                DefaultNoteText.Text = UiFormatting.ErrorText(_backgroundError, "账号已识别，额度暂不可用。");
                DefaultNoteText.Visibility = Visibility.Visible;
            }
        }
        else if (_busy)
        {
            DefaultEmailText.Text = !string.IsNullOrEmpty(currentEmail) ? currentEmail : "正在检测默认账号…";
            DefaultNoteText.Text = "正在后台刷新额度…";
            DefaultNoteText.Visibility = Visibility.Visible;
        }
        else if (_backgroundError == "agy_sign_in_required")
        {
            DefaultEmailText.Text = "AGY 尚未登录";
            DefaultNoteText.Text = "点击「＋ 登录新账号」即可登录并加入账号库。";
            DefaultNoteText.Visibility = Visibility.Visible;
        }
        else if (lastDefault is not null)
        {
            DefaultEmailText.Text = lastDefault.Email;
            DefaultNoteText.Text = !string.IsNullOrEmpty(_backgroundError)
                ? UiFormatting.ErrorText(_backgroundError)
                : $"缓存于 {UiFormatting.LocalTime(lastDefault.CapturedAt)}";
            DefaultNoteText.Visibility = Visibility.Visible;
        }
        else
        {
            DefaultEmailText.Text = "尚未检测到当前正在使用的账号";
            DefaultNoteText.Text = !string.IsNullOrEmpty(_backgroundError)
                ? UiFormatting.ErrorText(_backgroundError)
                : "点击「刷新额度」或「＋ 登录新账号」开始管理。";
            DefaultNoteText.Visibility = Visibility.Visible;
        }

        CliVersionText.Text = string.IsNullOrEmpty(_cliVersion) ? "AGY CLI" : $"AGY {_cliVersion}";
        if (_smoke && _nextAutoDue == DateTimeOffset.MaxValue) ScheduleFromCache();
        UpdateScheduleStatusText(prefs);

        StopBatchButton.Visibility = _batchActive ? Visibility.Visible : Visibility.Collapsed;

        // Recovery Banner
        if (recovery is not null)
        {
            RecoveryBanner.Visibility = Visibility.Visible;
            RecoveryMessageText.Text = recovery.Message;
            RestoreRecoveryButton.Visibility = recovery.CanRestore ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            RecoveryBanner.Visibility = Visibility.Collapsed;
        }

        // Toolbar buttons
        RefreshAllButton.IsEnabled = !_busy;
        AddLoginButton.IsEnabled = CanStartUserAction;
        ExportAccountsButton.IsEnabled = !_busy && accounts.Count > 0;
        ImportAccountsButton.IsEnabled = !_busy;

        // Filter visibility
        var term = (FilterBox.Text ?? "").Trim();
        FilterPanel.Visibility = accounts.Count > 4 || !string.IsNullOrEmpty(term) ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrEmpty(term))
        {
            accounts = accounts.Where(a =>
                a.Email.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                a.Alias.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        if (prefs.OrderMode == "current_first" && !string.IsNullOrEmpty(currentEmail))
        {
            accounts = accounts.OrderByDescending(a => a.Email.Equals(currentEmail, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // Build Card VMs (CodexTools style: Email-first, Plan subtitle, human status badge)
        var vms = new List<AccountCardVm>();
        foreach (var acc in accounts)
        {
            var isCurrent = !string.IsNullOrEmpty(currentEmail) && acc.Email.Equals(currentEmail, StringComparison.OrdinalIgnoreCase);
            var hasProf = profMap.TryGetValue(acc.Email, out var hasPrev);
            var isRefreshing = _busy && acc.Email.Equals(_activeRefreshingEmail, StringComparison.OrdinalIgnoreCase);
            _cardErrors.TryGetValue(acc.Email, out var errCode);
            _cardVerifyUrls.TryGetValue(acc.Email, out var vUrl);

            var buckets = new List<BucketItemVm>();
            var extraCount = 0;
            var anyDepleted = false;
            if (acc.Snapshot is not null && acc.Snapshot.Quota.Count > 0)
            {
                var allItems = acc.Snapshot.Quota.ToList();
                foreach (var (k, b) in allItems.Take(6))
                {
                    if (!b.Disabled && b.RemainingFraction is <= 0.0) anyDepleted = true;
                    var (amt, frac, brush) = UiFormatting.FormatBucket(b);
                    buckets.Add(new BucketItemVm
                    {
                        Name = UiFormatting.BucketLabel(k),
                        AmountText = amt,
                        PercentValue = (frac ?? 0) * 100.0,
                        ShowBar = frac.HasValue,
                        ValueBrush = brush,
                        BarBrush = brush,
                        ResetText = UiFormatting.RelativeTime(b.ResetTime, isReset: true),
                    });
                }
                extraCount = Math.Max(0, allItems.Count - 6);
            }

            // Human-friendly status badge
            string statusText;
            MediaColor bgColor, fgColor;
            if (isRefreshing)
            {
                statusText = _waitingGap ? "等待中" : "刷新中";
                bgColor = MediaColor.FromRgb(0xEA, 0xF2, 0xFF);
                fgColor = MediaColor.FromRgb(0x25, 0x63, 0xEB);
            }
            else if (errCode is "usage_verification_required" or "usage_ineligible")
            {
                statusText = "需验证";
                bgColor = MediaColor.FromRgb(0xFE, 0xF2, 0xF2);
                fgColor = MediaColor.FromRgb(0xB4, 0x23, 0x18);
            }
            else if (!string.IsNullOrEmpty(errCode))
            {
                statusText = "刷新失败";
                bgColor = MediaColor.FromRgb(0xFE, 0xF2, 0xF2);
                fgColor = MediaColor.FromRgb(0xB4, 0x23, 0x18);
            }
            else if (buckets.Count > 0 && anyDepleted)
            {
                statusText = "已用尽";
                bgColor = MediaColor.FromRgb(0xFF, 0xF7, 0xE6);
                fgColor = MediaColor.FromRgb(0xB4, 0x53, 0x09);
            }
            else if (buckets.Count > 0)
            {
                statusText = "正常";
                bgColor = MediaColor.FromRgb(0xEC, 0xFD, 0xF3);
                fgColor = MediaColor.FromRgb(0x02, 0x7A, 0x48);
            }
            else
            {
                statusText = "待刷新";
                bgColor = MediaColor.FromRgb(0xF2, 0xF4, 0xF7);
                fgColor = MediaColor.FromRgb(0x66, 0x70, 0x85);
            }

            // Subtitle: show custom alias only (subscription tier has its own badge next to email)
            var defaultAlias = AgyTools.Core.Services.Validation.DefaultAliasForEmail(acc.Email);
            var hasCustomAlias = !string.IsNullOrWhiteSpace(acc.Alias) &&
                                 !acc.Alias.Equals(acc.Email, StringComparison.OrdinalIgnoreCase) &&
                                 !acc.Alias.Equals(defaultAlias, StringComparison.OrdinalIgnoreCase);
            var plan = acc.Snapshot?.PlanTier;
            var planBadge = UiFormatting.FormatPlanTierBadge(plan);
            var subtitle = hasCustomAlias ? acc.Alias : "";

            var showPrimary = !isCurrent;
            var primaryLabel = hasProf ? "切换到此账号" : "重新登录";
            var canPrimary = CanStartUserAction && (recovery is null || !hasProf);
            var canRefreshCard = !_busy && (hasProf || isCurrent);

            var cacheLifetime = TimeSpan.FromMinutes(Math.Clamp(prefs.AutoRefreshMinutes, 2, 60));
            var canAutoCard = (hasProf || isCurrent) && errCode is not ("usage_verification_required" or "usage_ineligible");
            var cardVm = new AccountCardVm
            {
                Email = acc.Email,
                TitleText = acc.Email,
                SubtitleText = subtitle,
                PlanBadgeText = planBadge?.Label ?? "",
                PlanTooltip = plan ?? "",
                PlanBadgeBg = planBadge?.Bg ?? UiFormatting.BrushMuted,
                PlanBadgeFg = planBadge?.Fg ?? UiFormatting.BrushMuted,
                IsCurrent = isCurrent,
                HasProfile = hasProf,
                HasPreviousProfile = hasPrev,
                StatusBadge = statusText,
                StatusBgBrush = new SolidColorBrush(bgColor),
                StatusFgBrush = new SolidColorBrush(fgColor),
                CardBorderBrush = isCurrent
                    ? new SolidColorBrush(MediaColor.FromRgb(0x93, 0xC5, 0xFD))
                    : new SolidColorBrush(MediaColor.FromRgb(0xE4, 0xE7, 0xEC)),
                Buckets = buckets,
                HasExtraBuckets = extraCount > 0,
                ExtraBucketsHint = $"另有 {extraCount} 组额度，请点击「用量详情」查看",
                CapturedAtIso = acc.Snapshot?.CapturedAt,
                NextDueUtc = QuotaCachePolicy.GetSnapshotDueUtc(acc.Snapshot, cacheLifetime),
                CanAutoRefresh = canAutoCard,
                IsRefreshing = isRefreshing,
                WaitingGap = _waitingGap,
                ValueEstimateText = UiFormatting.FormatQuotaValueCompact(acc.QuotaValue),
                ValueEstimateTooltip = UiFormatting.FormatQuotaValueTooltip(acc.QuotaValue),
                ValueEstimateBrush = UiFormatting.QuotaValueBrush(acc.QuotaValue),
                ValueEstimateFontWeight = UiFormatting.QuotaValueFontWeight(acc.QuotaValue),
                ErrorText = string.IsNullOrEmpty(errCode) ? null : UiFormatting.ErrorText(errCode),
                HasVerificationUrl = !string.IsNullOrEmpty(vUrl),
                ShowRetryButton = !string.IsNullOrEmpty(errCode) && (hasProf || isCurrent),
                RetryLabel = isRefreshing ? "重试中…" : "重试",
                CanRefreshCard = canRefreshCard,
                PrimaryActionLabel = primaryLabel,
                ShowPrimaryAction = showPrimary,
                CanPrimaryAction = canPrimary,
                NotBusy = !_busy,
            };
            cardVm.RefreshTimeDisplay(cacheLifetime, prefs.AutoRefreshEnabled);
            vms.Add(cardVm);
        }

        _currentCards = vms;
        CardsList.ItemsSource = vms;
        EmptyStateCard.Visibility = vms.Count == 0 && string.IsNullOrEmpty(term) ? Visibility.Visible : Visibility.Collapsed;
        CardsScroll.Visibility = EmptyStateCard.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    public async Task RefreshRoundAsync(bool force, bool automatic)
    {
        if (_busy || _preempting) return;
        var task = RefreshRoundCoreAsync(force, automatic);
        _refreshTask = task;
        try { await task; }
        finally
        {
            if (ReferenceEquals(_refreshTask, task)) _refreshTask = null;
        }
    }

    private async Task RefreshRoundCoreAsync(bool force, bool automatic)
    {
        _busy = true;
        _batchActive = true;
        _refreshActive = true;
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;
        var hadFailure = false;
        var now = DateTimeOffset.UtcNow;
        var lifetime = CacheLifetime();
        var docBefore = _store.ReadSnapshot();
        var needDefault = force || !IsDefaultCacheFresh(docBefore, now, lifetime);

        _setHostStatus(needDefault ? "正在核对当前默认账号…" : "正在后台更新过期额度…");
        RenderView();

        try
        {
            var prefs = docBefore.Preferences;
            var cliPath = prefs.SelectedCliPath;
            QueryObservation? obs = null;

            if (needDefault)
            {
                WindowsCredentialData? slotBefore = null;
                try { slotBefore = new WindowsCredentialSlot().Get(); } catch { }

                try
                {
                    obs = await _interval.RunAsync(
                        token => _cli.QueryDefaultAsync(cliPath, _store, token),
                        waitSec => Dispatcher.Invoke(() =>
                        {
                            _activeRefreshingEmail = null;
                            _waitingGap = true;
                            _waitUntilUtc = DateTimeOffset.UtcNow.AddSeconds(waitSec);
                            _setHostStatus($"等待 {Math.Ceiling(waitSec)} 秒后刷新默认账号…");
                        }),
                        ct);
                    _waitingGap = false;
                    _waitUntilUtc = null;
                    _defaultObservation = obs;
                    _cliVersion = obs.CliVersion;
                    _backgroundError = obs.QuotaReady ? null : obs.QuotaError;
                    _store.RecordDefaultObservation(obs);
                    if (obs.QuotaReady)
                    {
                        _cardErrors.Remove(obs.Email);
                        _cardVerifyUrls.Remove(obs.Email);
                        CheckQuotaAlerts(obs.Email, obs.Snapshot);
                    }
                    else if (!string.IsNullOrEmpty(obs.QuotaError))
                    {
                        hadFailure = true;
                        _cardErrors[obs.Email] = obs.QuotaError;
                        if (!string.IsNullOrEmpty(obs.VerificationUrl)) _cardVerifyUrls[obs.Email] = obs.VerificationUrl;
                    }

                    // Always auto-save verified current system login (matching CodexTools).
                    // Allow saving even if AGY silently renewed access_token during the query (same refresh_token).
                    if (slotBefore is not null)
                    {
                        try
                        {
                            var slotAfter = new WindowsCredentialSlot().Get();
                            var sameCred = slotAfter is not null && slotAfter.Equals(slotBefore);
                            var sameRefreshToken = false;
                            if (!sameCred && slotAfter is not null)
                            {
                                var rtBefore = ProfileService.ExtractRefreshToken(slotBefore);
                                var rtAfter = ProfileService.ExtractRefreshToken(slotAfter);
                                sameRefreshToken = !string.IsNullOrEmpty(rtBefore) &&
                                                   string.Equals(rtBefore, rtAfter, StringComparison.Ordinal);
                            }
                            if (sameCred || sameRefreshToken)
                            {
                                var payload = new LoginProfilePayload
                                {
                                    Format = AppConstants.WindowsLoginFormat,
                                    Email = obs.Email,
                                    Windows = slotAfter!,
                                };
                                _profiles.SaveProfile(payload, auto: true, verifySourceSlot: true);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn($"auto-save default login skipped: {ex.Message}");
                        }
                    }
                    WarnEligibilityIfNeeded(obs.Email, obs.QuotaError);
                }
                catch (DomainException ex) when (ex.Code == "usage_cancelled")
                {
                    _setHostStatus("已停止本次刷新。");
                    return;
                }
                catch (DomainException ex)
                {
                    hadFailure = true;
                    _backgroundError = ex.Code;
                    if (!string.IsNullOrEmpty(ex.CliVersion)) _cliVersion = ex.CliVersion;
                    _logger.Warn($"default refresh error: {ex.Code}");
                }
                RenderView();
            }

            string? circuitAbort = _backgroundError is "usage_rate_limited" or "usage_network" ? _backgroundError : null;
            if (!ct.IsCancellationRequested && circuitAbort is null)
            {
                var skipDefault = obs is not null && (obs.QuotaReady || obs.QuotaError is "usage_verification_required" or "usage_ineligible")
                    ? obs.Email : null;
                var nowAfter = DateTimeOffset.UtcNow;
                var targets = _store.ListAccounts()
                    .Where(a => !a.Email.Equals(skipDefault, StringComparison.OrdinalIgnoreCase))
                    .Where(a => force || !IsSnapshotFresh(a.Snapshot, nowAfter, lifetime))
                    .Where(a => !automatic || !(_cardErrors.TryGetValue(a.Email, out var c) && c is "usage_verification_required" or "usage_ineligible"))
                    .Select(a => a.Email)
                    .ToList();

                if (targets.Count > 0)
                {
                    var report = await _profiles.RefreshManyAsync(
                        targets, _interval, cliPath,
                        onWait: (email, sec) => Dispatcher.Invoke(() =>
                        {
                            _activeRefreshingEmail = email;
                            _waitingGap = true;
                            _waitUntilUtc = DateTimeOffset.UtcNow.AddSeconds(sec);
                            _setHostStatus($"等待 {Math.Ceiling(sec)} 秒后刷新 {email}…");
                            RenderView();
                        }),
                        onStart: email => Dispatcher.Invoke(() =>
                        {
                            _activeRefreshingEmail = email;
                            _waitingGap = false;
                            _waitUntilUtc = null;
                            _setHostStatus($"正在刷新 {email}…");
                            RenderView();
                        }),
                        onResult: item => Dispatcher.Invoke(() =>
                        {
                            _waitingGap = false;
                            _waitUntilUtc = null;
                            ApplyCardRefreshResult(item);
                            RenderView();
                        }),
                        cancellationToken: ct);
                    if (report.Failed > 0) hadFailure = true;
                    circuitAbort = report.AbortedReason;
                    var totalOk = report.Updated + (obs?.QuotaReady == true ? 1 : 0);
                    _setHostStatus(report.AbortedReason == "usage_rate_limited"
                        ? $"已暂停本轮刷新（请求限流）：成功 {totalOk} · 5 分钟后自动重试"
                        : report.AbortedReason == "usage_network"
                            ? $"已暂停本轮刷新（网络连接异常）：成功 {totalOk} · 稍后自动重试"
                            : report.Cancelled
                                ? $"已停止刷新：成功 {totalOk} · 失败 {report.Failed}"
                                : $"刷新完成：成功 {totalOk} · 失败 {report.Failed}");
                }
                else if (obs is not null)
                {
                    _setHostStatus(obs.QuotaReady ? $"已刷新 {obs.Email}，其余账号缓存仍有效。" : UiFormatting.ErrorText(_backgroundError, "默认账号已识别。"));
                }
                else if (needDefault)
                {
                    _setHostStatus(UiFormatting.ErrorText(_backgroundError, "未检测到默认账号。"));
                }
                else
                {
                    _setHostStatus("所有账号额度缓存均有效。");
                }
            }
            else if (circuitAbort is not null)
            {
                _setHostStatus(circuitAbort == "usage_rate_limited"
                    ? "已暂停本轮刷新（请求限流），5 分钟后自动重试。"
                    : "已暂停本轮刷新（网络连接异常），稍后自动重试。");
            }
            ScheduleNextRound(hadFailure, rateLimited: circuitAbort == "usage_rate_limited");
        }
        finally
        {
            _busy = false;
            _batchActive = false;
            _refreshActive = false;
            _activeRefreshingEmail = null;
            _waitingGap = false;
            _waitUntilUtc = null;
            _opCts?.Dispose();
            _opCts = null;
            RenderView();
            ScheduleQuotaValueRecalc();
        }
    }

    private void ScheduleQuotaValueRecalc()
    {
        if (_smoke) return;
        if (_quotaValueRecalcRunning)
        {
            _quotaValueRecalcPending = true;
            return;
        }
        _ = RunQuotaValueRecalcLoopAsync();
    }

    private async Task RunQuotaValueRecalcLoopAsync()
    {
        _quotaValueRecalcRunning = true;
        try
        {
            do
            {
                _quotaValueRecalcPending = false;
                try
                {
                    await _usageStats.RecalculateQuotaValuesAsync(_store);
                    await Dispatcher.InvokeAsync(RenderView);
                }
                catch (Exception ex)
                {
                    _logger.Warn($"quota value recalculation skipped: {ex.Message}");
                }
            } while (_quotaValueRecalcPending);
        }
        finally
        {
            _quotaValueRecalcRunning = false;
        }
    }

    private void ApplyCardRefreshResult(RefreshItemResult item)
    {
        if (string.IsNullOrEmpty(item.Error))
        {
            _cardErrors.Remove(item.Email);
            _cardVerifyUrls.Remove(item.Email);
            _eligibilityShown.RemoveWhere(k => k.Email.Equals(item.Email, StringComparison.OrdinalIgnoreCase));
            var acc = _store.ListAccounts().FirstOrDefault(a => a.Email.Equals(item.Email, StringComparison.OrdinalIgnoreCase));
            if (acc?.Snapshot is not null) CheckQuotaAlerts(item.Email, acc.Snapshot);
            ScheduleQuotaValueRecalc();
        }
        else if (item.Status != "skipped")
        {
            _cardErrors[item.Email] = item.Error;
            if (!string.IsNullOrEmpty(item.VerificationUrl)) _cardVerifyUrls[item.Email] = item.VerificationUrl;
            else _cardVerifyUrls.Remove(item.Email);
            WarnEligibilityIfNeeded(item.Email, item.Error);
        }
    }

    private void CheckQuotaAlerts(string email, QuotaSnapshot? snap)
    {
        if (!_store.ReadSnapshot().Preferences.QuotaAlertsEnabled) return;
        foreach (var tr in _alerts.EvaluateSnapshot(email, snap).Take(2))
        {
            var label = UiFormatting.BucketLabel(tr.Bucket);
            if (tr.IsDepleted) _showToast("AGY 额度已耗尽", $"{email} · {label} 已降至 0%", true);
            else if (tr.IsIncreased) _showToast("AGY 额度已恢复", $"{email} · {label} 恢复至 {tr.Current}%", false);
        }
    }

    private void WarnEligibilityIfNeeded(string email, string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            _eligibilityShown.RemoveWhere(k => k.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
            return;
        }
        if (code is not ("usage_verification_required" or "usage_ineligible")) return;
        var key = (email.ToLowerInvariant(), code);
        if (!_eligibilityShown.Add(key)) return;
        var reason = code == "usage_verification_required"
            ? "AGY 官方要求验证此账号，暂时无法查询额度。"
            : "AGY 官方的账号使用资格检查未通过，暂时无法查询额度。";
        StyledDialogWindow.Show(
            _ownerWindow(),
            $"账号：{email}\n\n原因：{reason}\n\n请先通过 AGY 正常登录一次这个账号，完成官方提示的验证或其他处理。\n完成后回到工具箱，点击该账号的「重试」。",
            "账号需要在 AGY 中处理",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private async void RefreshAll_OnClick(object sender, RoutedEventArgs e) =>
        await RefreshRoundAsync(force: true, automatic: false);

    private void StopBatch_OnClick(object sender, RoutedEventArgs e)
    {
        try { _opCts?.Cancel(); } catch { }
        _setHostStatus("当前查询结束后停止刷新…");
    }

    private async Task<bool> PreemptActiveRefreshAsync(string statusMessage)
    {
        if (_preempting) return false;
        if (!_busy) return true;
        if (!_refreshActive) return false;
        _preempting = true;
        _setHostStatus(statusMessage);
        RenderView();
        try
        {
            try { _opCts?.Cancel(); } catch { }
            var pending = _refreshTask;
            if (pending is not null)
            {
                try { await pending; } catch { }
            }
            return !_busy;
        }
        finally
        {
            _preempting = false;
            RenderView();
        }
    }

    private async void AddLogin_OnClick(object sender, RoutedEventArgs e)
    {
        if (!CanStartUserAction) return;
        if (!await PreemptActiveRefreshAsync("正在停止后台刷新，准备打开登录窗口…")) return;
        OpenLoginDialog(expectedEmail: null);
    }

    private async void OpenLoginDialog(string? expectedEmail)
    {
        if (_busy) return;
        var cliPath = _store.ReadSnapshot().Preferences.SelectedCliPath;
        var dlg = new LoginWindow(_cli, _profiles, _interval, cliPath, expectedEmail) { Owner = _ownerWindow() };
        dlg.ShowDialog();
        var saved = dlg.SavedObservation;
        if (saved is not null)
        {
            if (saved.QuotaReady)
            {
                _cardErrors.Remove(saved.Email);
                _cardVerifyUrls.Remove(saved.Email);
                CheckQuotaAlerts(saved.Email, saved.Snapshot);
            }
            else if (!string.IsNullOrEmpty(saved.QuotaError))
            {
                _cardErrors[saved.Email] = saved.QuotaError;
                if (!string.IsNullOrEmpty(saved.VerificationUrl)) _cardVerifyUrls[saved.Email] = saved.VerificationUrl;
                WarnEligibilityIfNeeded(saved.Email, saved.QuotaError);
            }
            _setHostStatus($"已保存 {saved.Email}，当前默认账号未改变。");
            RenderView();
            if (!saved.QuotaReady && saved.QuotaError is not ("usage_verification_required" or "usage_ineligible"))
                await RefreshSingleProfileAsync(saved.Email);
        }
        else
        {
            RenderView();
        }
    }

    private async Task RefreshSingleProfileAsync(string email)
    {
        if (_busy || _preempting) return;
        var task = RefreshSingleProfileCoreAsync(email);
        _refreshTask = task;
        try { await task; }
        finally
        {
            if (ReferenceEquals(_refreshTask, task)) _refreshTask = null;
        }
    }

    private async Task RefreshSingleProfileCoreAsync(string email)
    {
        _busy = true;
        _refreshActive = true;
        _activeRefreshingEmail = email;
        _opCts = new CancellationTokenSource();
        RenderView();
        try
        {
            var cliPath = _store.ReadSnapshot().Preferences.SelectedCliPath;
            var obs = await _profiles.RefreshOneAsync(
                email, _interval, cliPath,
                waitSec => Dispatcher.Invoke(() =>
                {
                    _waitingGap = true;
                    _waitUntilUtc = DateTimeOffset.UtcNow.AddSeconds(waitSec);
                    _setHostStatus($"等待 {Math.Ceiling(waitSec)} 秒后刷新 {email}…");
                    RenderView();
                }),
                () => Dispatcher.Invoke(() =>
                {
                    _waitingGap = false;
                    _waitUntilUtc = null;
                    _setHostStatus($"正在刷新 {email}…");
                    RenderView();
                }),
                _opCts.Token);
            ApplyCardRefreshResult(new RefreshItemResult(
                email, obs.QuotaReady ? "updated" : "error", obs.QuotaReady, obs.ProfileUpdated == true,
                obs.QuotaReady ? null : obs.QuotaError ?? "usage_failed", obs.VerificationUrl));
            _setHostStatus(obs.QuotaReady ? $"{email} 额度已刷新。" : $"{email}：{UiFormatting.ErrorText(obs.QuotaError)}");
        }
        catch (DomainException ex)
        {
            if (ex.Code != "usage_cancelled")
            {
                _cardErrors[email] = ex.Code;
                _setHostStatus($"{email} 刷新失败：{UiFormatting.ErrorText(ex.Code, ex.Message)}");
            }
        }
        finally
        {
            _busy = false;
            _refreshActive = false;
            _activeRefreshingEmail = null;
            _waitingGap = false;
            _waitUntilUtc = null;
            _opCts?.Dispose();
            _opCts = null;
            RenderView();
        }
    }

    private async void RefreshCard_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton { Tag: string email } || _busy) return;
        var hasProf = _profiles.ListProfilesWithPreviousFlag().ContainsKey(email);
        if (hasProf) await RefreshSingleProfileAsync(email);
        else await RefreshRoundAsync(force: true, automatic: false);
    }

    private void AllUsageStats_OnClick(object sender, RoutedEventArgs e)
    {
        var win = new UsageStatsWindow(_usageStats) { Owner = _ownerWindow() };
        win.ShowDialog();
    }

    private void DetailsCard_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton { Tag: string email }) return;
        var acc = _store.ListAccounts().FirstOrDefault(a => a.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
        if (acc is null) return;
        var win = new DetailsWindow(acc, _usageStats) { Owner = _ownerWindow() };
        win.ShowDialog();
    }

    private async void PrimaryCardAction_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton { Tag: string email } || !CanStartUserAction) return;
        if (!await PreemptActiveRefreshAsync($"正在停止后台刷新，准备切换到 {email}…")) return;
        var hasProf = _profiles.ListProfilesWithPreviousFlag().ContainsKey(email);
        if (!hasProf)
        {
            OpenLoginDialog(expectedEmail: email);
            return;
        }

        SwitchProcessSnapshot? processSnapshot = null;
        var restartDesktop = false;
        _confirmingSwitch = true;
        RenderView();
        try
        {
            processSnapshot = _smoke
                ? SwitchProcessSnapshot.Empty
                : await Task.Run(() => _processRuntime.Inspect());

            if (processSnapshot.ShouldPromptBeforeSwitch)
            {
                var dlg = new SwitchProcessWarningWindow(email, processSnapshot, () => _processRuntime.Inspect());
                var owner = _ownerWindow();
                if (owner is not null && owner.IsLoaded && owner.IsVisible)
                    dlg.Owner = owner;
                else
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dlg.ShowDialog();

                if (dlg.Choice == SwitchProcessChoice.Cancel)
                {
                    _setHostStatus("已取消切换账号。");
                    return;
                }
                restartDesktop = dlg.Choice == SwitchProcessChoice.SwitchAndRestartAntigravityDesktop;
                processSnapshot = dlg.LatestSnapshot;
            }
        }
        finally
        {
            _confirmingSwitch = false;
            RenderView();
        }

        await SwitchToAccountAsync(email, restartDesktop, processSnapshot);
    }

    private async Task SwitchToAccountAsync(
        string targetEmail,
        bool restartAntigravityDesktop = false,
        SwitchProcessSnapshot? processSnapshot = null)
    {
        // Direct one-click switch (matching CodexTools; crash-safe recovery & source preservation run automatically)
        var source = _defaultObservation?.Email ?? _store.ReadSnapshot().LastDefaultObservation?.Email;
        _busy = true;
        _setHostStatus($"正在切换到 {targetEmail}…");
        RenderView();
        try
        {
            var cliPath = _store.ReadSnapshot().Preferences.SelectedCliPath;
            // Explicit manual switch executes immediately (matching CLI profile-switch) without waiting on the 15s background polling throttle.
            var obs = await _profiles.SwitchAsync(targetEmail, source, cliPath);
            _defaultObservation = obs;
            _backgroundError = obs.QuotaReady ? null : obs.QuotaError;
            if (obs.QuotaReady) CheckQuotaAlerts(obs.Email, obs.Snapshot);

            if (restartAntigravityDesktop)
            {
                _setHostStatus($"已切换到 {targetEmail}，正在强制重启 Antigravity Desktop…");
                try
                {
                    var restart = await _processRuntime.ForceRestartAntigravityDesktopAsync(processSnapshot);
                    var standaloneNote = (processSnapshot?.StandaloneAgyCount ?? 0) > 0
                        ? $"（另有 {processSnapshot!.StandaloneAgyCount} 个外部 agy 进程仍在运行）"
                        : "";
                    _setHostStatus($"已切换到 {targetEmail}，并已重启 Antigravity Desktop。{standaloneNote}");
                    if (restart.Warnings.Count > 0)
                        _logger.Warn("Antigravity Desktop restart warnings: " + string.Join("; ", restart.Warnings));
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Antigravity Desktop force restart failed after switching to {SafeLogger.EmailFingerprint(targetEmail)}: {ex.Message}");
                    var reason = ex is DomainException dex
                        ? UiFormatting.ErrorText(dex.Code, dex.Message)
                        : ex.Message;
                    StyledDialogWindow.Show(
                        _ownerWindow(),
                        $"账号已成功切换到 {targetEmail}，但强制重启 Antigravity Desktop 未完成：\n\n{reason}\n\n请手动重启 Antigravity Desktop 以立即使用新账号。",
                        "Antigravity Desktop 重启未完成",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    _setHostStatus($"已切换到 {targetEmail}，但 Antigravity Desktop 重启未完成，请手动重启。");
                }
            }
            else
            {
                _setHostStatus($"已切换到 {targetEmail}。" + (obs.QuotaReady ? "额度已更新。" : ""));
            }
            WarnEligibilityIfNeeded(obs.Email, obs.QuotaError);
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "切换失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            _setHostStatus($"切换未完成：{UiFormatting.ErrorText(ex.Code, ex.Message)}");
        }
        finally
        {
            try { _store.MarkQueryFinishedUnix(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0); } catch { }
            _busy = false;
            RenderView();
        }
    }

    private void OpenVerification_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton { Tag: string email }) return;
        if (_cardVerifyUrls.TryGetValue(email, out var url) && AgyCliService.IsAllowedVerificationUrl(url))
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                _setHostStatus($"已打开官方验证页，完成后请回到工具箱点击 {email} 的「重试」。");
            }
            catch
            {
                _setHostStatus("未能打开浏览器，请在官方 AGY 中登录该账号完成验证。");
            }
        }
    }

    private void MoreCardMenu_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton { Tag: string email } btn || _busy) return;
        var hasProf = _profiles.ListProfilesWithPreviousFlag().TryGetValue(email, out var hasPrev);
        var menu = new WpfContextMenu();
        void Add(string text, Action action)
        {
            var mi = new WpfMenuItem { Header = text };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }

        if (hasProf) Add("刷新此账号", () => _ = RefreshSingleProfileAsync(email));
        Add("重新登录…", () => OpenLoginDialog(expectedEmail: email));
        if (hasProf)
        {
            Add("导出此账号 (JSON)…", () => ExportSingleProfile(email, previous: false));
            if (hasPrev) Add("导出上一版登录…", () => ExportSingleProfile(email, previous: true));
        }
        menu.Items.Add(new WpfSeparator());
        Add("移除账号…", () => RemoveAccount(email));

        menu.PlacementTarget = btn;
        menu.IsOpen = true;
    }

    private void ExportSingleProfile(string email, bool previous)
    {
        var dlg = new WpfSaveFileDialog
        {
            Title = "导出账号登录（原始 JSON，请妥善保管）",
            Filter = "AGY 登录 JSON (*.json)|*.json",
            FileName = $"{email.Split('@')[0]}{(previous ? "-prev" : "")}-login.json",
            OverwritePrompt = false,
        };
        if (dlg.ShowDialog(_ownerWindow()) != true) return;
        try
        {
            _profiles.ExportProfile(email, dlg.FileName, previous);
            _setHostStatus($"已导出 {email}。");
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RemoveAccount(string email)
    {
        if (StyledDialogWindow.Show(
                _ownerWindow(),
                $"从工具箱移除 {email}？（同时删除本地登录档案与额度缓存，不会退出系统当前 AGY 登录）",
                "移除账号", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            // P1-04: Share unified removal with CLI; surface file deletion errors honestly.
            _profiles.RemoveAccountComplete(email);
            _cardErrors.Remove(email);
            _cardVerifyUrls.Remove(email);
            _setHostStatus($"已移除 {email}。");
            RenderView();
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "移除失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportAccounts_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dlg = new WpfSaveFileDialog
        {
            Title = "导出账号",
            Filter = "Zip 压缩包 (*.zip)|*.zip",
            FileName = $"agy-accounts-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(_ownerWindow()) != true) return;
        try
        {
            var res = _transfer.ExportAccountsZip(dlg.FileName, replace: true);
            _setHostStatus($"已导出 {res.Accounts} 个账号（含 {res.Profiles} 份登录、{res.Snapshots} 份缓存）。");
            StyledDialogWindow.Show(
                _ownerWindow(),
                $"已导出 {res.Accounts} 个账号（含 {res.Profiles} 份原始登录与 {res.Snapshots} 份额度缓存）到：\n{res.File}\n\n注意：压缩包含明文登录凭据，请妥善保管。",
                "导出成功");
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportAccounts_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dlg = new WpfOpenFileDialog
        {
            Title = "导入账号",
            Filter = "AGY 账号备份 (*.zip;*.json)|*.zip;*.json|Zip 压缩包 (*.zip)|*.zip|原始登录 JSON (*.json)|*.json",
            Multiselect = true,
            InitialDirectory = Directory.Exists(_store.Paths.BackupsDirectory) ? _store.Paths.BackupsDirectory : "",
        };
        if (dlg.ShowDialog(_ownerWindow()) != true || dlg.FileNames.Length == 0) return;

        try
        {
            var zipFiles = new List<(string Path, AccountBundlePreview Preview)>();
            var jsonPayloads = new List<LoginProfilePayload>();
            foreach (var file in dlg.FileNames)
            {
                if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    zipFiles.Add((file, TransferService.InspectAccountsZip(file)));
                else
                    jsonPayloads.Add(ProfileService.ReadExternalProfileFile(file));
            }

            if (StyledDialogWindow.Show(
                    _ownerWindow(),
                    "导入将把所选文件内的账号加入本机账号库：\n\n· 新邮箱账号直接加入\n· 同邮箱账号将以导入文件覆盖更新\n\n继续导入？（不会改变当前默认账号）",
                    "导入账号",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) != MessageBoxResult.Yes)
                return;

            var existingProfs = _profiles.ListProfilesWithPreviousFlag().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = 0;
            var updated = 0;
            var unchanged = 0;
            var caches = 0;

            foreach (var (path, _) in zipFiles)
            {
                var res = _transfer.ImportAccountsZip(path, overwriteProfiles: true);
                added += res.ProfilesAdded;
                updated += res.ProfilesUpdated;
                unchanged += res.ProfilesSkipped;
                caches += res.SnapshotsImported;
            }
            foreach (var payload in jsonPayloads)
            {
                var existed = existingProfs.Contains(payload.Email);
                var changed = _profiles.SaveProfile(payload, imported: true, overwriteImported: true);
                if (changed)
                {
                    if (existed) updated++; else added++;
                    existingProfs.Add(payload.Email);
                }
                else
                {
                    unchanged++;
                }
            }

            var parts = new List<string> { $"新增 {added}", $"更新 {updated}" };
            if (unchanged > 0) parts.Add($"无变化 {unchanged}");
            if (caches > 0) parts.Add($"缓存 {caches}");
            var summary = $"导入完成：{string.Join(" · ", parts)}。";
            _setHostStatus(summary);
            RenderView();
            StyledDialogWindow.Show(_ownerWindow(), summary, "导入成功");
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "导入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RecheckRecovery_OnClick(object sender, RoutedEventArgs e)
    {
        var notice = _profiles.InspectRecovery(checkLiveSlot: true);
        RenderView();
        if (notice is null) _setHostStatus("恢复状态已清除，账号切换已解锁。");
        else RecoveryMessageText.Text = notice.Message;
    }

    private async void RestoreRecovery_OnClick(object sender, RoutedEventArgs e)
    {
        var notice = _profiles.InspectRecovery(checkLiveSlot: true);
        if (notice is null || !notice.CanRestore || _busy) return;
        if (StyledDialogWindow.Show(
                _ownerWindow(),
                $"将使用切换前备份恢复账号 {notice.PreviousEmail}。是否继续？",
                "恢复切换前账号", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        _busy = true;
        _setHostStatus("正在恢复切换前账号…");
        RenderView();
        try
        {
            var obs = await _profiles.RestoreRecoveryAsync(notice.Id);
            _defaultObservation = obs;
            _setHostStatus($"已恢复并确认 {obs.Email}。");
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "恢复未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            try { _store.MarkQueryFinishedUnix(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0); } catch { }
            _busy = false;
            RenderView();
        }
    }

    private void AbandonRecovery_OnClick(object sender, RoutedEventArgs e)
    {
        var notice = _profiles.InspectRecovery();
        if (notice is null || _busy) return;
        if (StyledDialogWindow.Show(
                _ownerWindow(),
                "将未完成的恢复记录归档并解除切换锁定？（不会改动当前系统登录）",
                "保留当前并解除锁定", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        try
        {
            _profiles.AbandonRecovery(notice.Id);
            _setHostStatus("已解除恢复锁定。");
            RenderView();
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void FilterBox_OnTextChanged(object sender, TextChangedEventArgs e) => RenderView();
}
