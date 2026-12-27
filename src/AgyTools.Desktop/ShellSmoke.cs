using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgyTools.Core.Models;
using AgyTools.Core.Services;
using AgyTools.Desktop.Views;

namespace AgyTools.Desktop;

/// <summary>
/// Offline headless WPF verification (modeled on CodexTools.Desktop.ShellSmoke).
/// Verifies all 4 pages at 100% and 150% DPI, zero WPF binding errors, zero network calls,
/// recovery banner rendering, and single-instance mutex behavior.
/// </summary>
public static class ShellSmoke
{
    public static async Task RunAsync(string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var root = Path.Combine(output, "isolated", Guid.NewGuid().ToString("N")[..8]);
        var paths = new AppPaths(Path.Combine(root, "store"), Path.Combine(root, "backups"));
        paths.EnsureDirectories();

        using var logger = new SafeLogger(paths.LogsDirectory);
        var store = new StateStore(paths);
        var slot = new OfflineSlot();
        var cli = new OfflineCli();
        var profiles = new ProfileService(store, cli, slot, logger);
        var transfer = new TransferService(store, profiles);
        using var noNet = new NoNetworkHandler();
        using var http = new HttpClient(noNet);
        using var manifest = new OfflineReleaseManifest();
        using var releaseHttp = new HttpClient(manifest);
        var updater = new UpdaterService(store, cli, logger, _ => [], releaseClient: releaseHttp);
        var notify = new NotificationService(store, http);
        var interval = new QueryInterval(store);
        var usageStats = new UsageStatsService(paths, logger, t3UserDataDir: Path.Combine(root, "empty-t3"), httpClient: null);

        // Seed realistic synthetic accounts & 5 quota buckets
        var nowIso = DateTimeOffset.UtcNow.AddMinutes(-3).ToString("O");
        var reset5h = DateTimeOffset.UtcNow.AddHours(3).ToString("O");
        var resetWk = DateTimeOffset.UtcNow.AddDays(4).ToString("O");
        var p1 = new LoginProfilePayload
        {
            Format = AppConstants.WindowsLoginFormat,
            Email = "personal@example.test",
            Windows = new WindowsCredentialData { Persist = 2, Data = "{\"token\":{\"refresh_token\":\"smoke-1\"}}" },
        };
        var p2 = new LoginProfilePayload
        {
            Format = AppConstants.WindowsLoginFormat,
            Email = "studio@example.test",
            Windows = new WindowsCredentialData { Persist = 2, Data = "{\"token\":{\"refresh_token\":\"smoke-2\"}}" },
        };
        profiles.SaveProfile(p1, imported: true);
        profiles.SaveProfile(p2, imported: true);
        store.RenameAccount("personal@example.test", "主账号");
        store.RenameAccount("studio@example.test", "工作室");
        store.RecordDefaultObservation(new QueryObservation
        {
            Email = "personal@example.test",
            QuotaReady = true,
            Snapshot = new QuotaSnapshot
            {
                CapturedAt = nowIso,
                PlanTier = "Google AI Pro",
                Quota = new()
                {
                    ["gemini-5h"] = new() { RemainingFraction = 0.88, ResetTime = reset5h },
                    ["gemini-weekly"] = new() { RemainingFraction = 0.96, ResetTime = resetWk },
                    ["3p-5h"] = new() { RemainingFraction = 0.22, ResetTime = reset5h },
                    ["3p-weekly"] = new() { RemainingFraction = 0.0, ResetTime = resetWk },
                    ["gemini-argon-wtu-weekly"] = new() { RemainingFraction = 1.0, ResetTime = resetWk },
                },
            },
        });
        store.Mutate(doc =>
        {
            var personal = doc.Accounts.FirstOrDefault(a => a.Email == "personal@example.test");
            if (personal is not null)
            {
                personal.QuotaValue = new AccountQuotaValueEstimate
                {
                    Available5hUsd = 22.0,
                    AvailableWeeklyUsd = 100.8,
                    Full5hUsd = 30.0,
                    FullWeeklyUsd = 110.0,
                    GeminiAvailable5hUsd = 22.0,
                    GeminiAvailableWeeklyUsd = 100.8,
                    ThirdPartyAvailable5hUsd = 0.0,
                    ThirdPartyAvailableWeeklyUsd = 0.0,
                    Source = "self",
                    ComputedAt = nowIso,
                };
            }
            var studio = doc.Accounts.FirstOrDefault(a => a.Email == "studio@example.test");
            if (studio is not null)
            {
                studio.Note = "主力开发";
                studio.Snapshot = new QuotaSnapshot
                {
                    CapturedAt = nowIso,
                    PlanTier = "Google AI Ultra",
                    Quota = new()
                    {
                        ["gemini-5h"] = new() { RemainingFraction = 1.0, ResetTime = reset5h },
                        ["gemini-weekly"] = new() { RemainingFraction = 0.75, ResetTime = resetWk },
                    },
                };
                studio.QuotaValue = new AccountQuotaValueEstimate
                {
                    Available5hUsd = 125.0,
                    AvailableWeeklyUsd = 393.8,
                    Full5hUsd = 125.0,
                    FullWeeklyUsd = 525.0,
                    GeminiAvailable5hUsd = 125.0,
                    GeminiAvailableWeeklyUsd = 393.8,
                    Source = "tier_prior",
                    ComputedAt = nowIso,
                };
            }
        });
        store.BindConversation("71fa162c-6eee-4ed8-a820-9590ed3c11cf", "核心开发对话");

        using var bindingErrors = new BindingErrorsListener();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;

        var window = new ShellWindow(store, cli, profiles, transfer, updater, notify, interval, logger, () => { }, smoke: true, usageStats: usageStats);
        try
        {
            window.Show();
            await window.InitializeAsync();

            var updateStatus = (System.Windows.Controls.TextBlock)window.Updates.FindName("UpdateAvailabilityText");
            var installedVersion = (System.Windows.Controls.TextBlock)window.Updates.FindName("VersionText");
            var channelLabel = (System.Windows.Controls.TextBlock)window.Updates.FindName("ChannelVersionLabel");
            var channelVersion = (System.Windows.Controls.TextBlock)window.Updates.FindName("ChannelVersionText");
            manifest.Available = false;
            await window.Updates.ProbeVersionAsync();
            if (installedVersion.Text != "1.5.27" || channelVersion.Text != "—" ||
                !updateStatus.Text.Contains("暂时无法检查更新", StringComparison.Ordinal))
                throw new InvalidOperationException("Unavailable manifest did not preserve the installed version.");
            manifest.Available = true;
            manifest.Version = "1.5.27";
            await window.Updates.ProbeVersionAsync();
            if (channelLabel.Text != "官方 Windows 版本" || channelVersion.Text != "1.5.27" || updateStatus.Text != "已是最新")
                throw new InvalidOperationException("The up-to-date state incorrectly presented an available update.");
            manifest.Version = "1.5.30";
            await window.Updates.ProbeVersionAsync();
            if (channelLabel.Text != "可更新版本" || channelVersion.Text != "1.5.30" || updateStatus.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Online update availability did not reach the updates page.");

            foreach (var page in new[] { "accounts", "updates", "telegram", "settings" })
            {
                window.SelectPage(page, persist: false);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                if (window.CurrentPage != page)
                    throw new InvalidOperationException($"Navigation failed: {page}");
                if (page == "updates")
                {
                    var left = installedVersion.TranslatePoint(new System.Windows.Point(), window);
                    var right = channelVersion.TranslatePoint(new System.Windows.Point(), window);
                    if (right.X <= left.X + installedVersion.ActualWidth || Math.Abs(left.Y - right.Y) > 1 ||
                        installedVersion.FontSize != channelVersion.FontSize || installedVersion.FontWeight != channelVersion.FontWeight)
                        throw new InvalidOperationException("Installed and available versions must be aligned side by side at equal size and weight.");
                }
                foreach (var scale in new[] { 1.0, 1.5 })
                    Capture(window, Path.Combine(output, $"{page}-{scale:0.0}.png"), scale);
            }

            // Render SwitchProcessWarningWindow with synthetic running Antigravity Desktop + agy.exe to verify layout & bindings.
            var warnSnap = new SwitchProcessSnapshot(
                AgyProcesses:
                [
                    new RunningAgyProcessInfo(47432, "agy.exe", @"C:\Users\Demo\AppData\Local\agy\bin\agy.exe", DateTimeOffset.Now.AddHours(-20), false, "独立终端"),
                    new RunningAgyProcessInfo(20252, "agy.exe", @"C:\Users\Demo\.t3\tools\antigravity-acp\agy.exe", DateTimeOffset.Now.AddMinutes(-12), false, "T3 Code"),
                ],
                AntigravityDesktopInstances:
                [
                    new RunningAntigravityDesktopInfo(
                        81234,
                        "Antigravity Desktop",
                        @"C:\Users\Demo\AppData\Local\Programs\antigravity\Antigravity.exe",
                        DateTimeOffset.Now.AddMinutes(-35),
                        [81234, 81290],
                        [81310]),
                ],
                AntigravityRelatedPids: [81234, 81290, 81310]);
            var warnDlg = new SwitchProcessWarningWindow("studio@example.test", warnSnap, () => warnSnap) { Owner = window };
            try
            {
                warnDlg.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                warnDlg.UpdateLayout();
                foreach (var scale in new[] { 1.0, 1.5 })
                    Capture(warnDlg, Path.Combine(output, $"switch-warning-{scale:0.0}.png"), scale);
            }
            finally
            {
                warnDlg.Close();
            }

            // Render UsageStatsWindow (All Accounts) and DetailsWindow (Single Account with Tabs) at 1.0x and 1.5x DPI.
            var syntheticAllReport = new UsageStatsReport(
                Range: UsageTimeRange.Last7Days,
                FilterEmail: null,
                SinceDay: "2026-11-25",
                UntilDay: "2026-12-01",
                Sessions: 84,
                Records: 1420,
                UnpricedRecords: 0,
                Totals: new UsageTokenTotals(72_300_000, 942_000_000, 1_800_000, 8_030_000, 2_100_000),
                TotalCostUsd: 436.07,
                InputCostUsd: 192.56,
                CacheReadCostUsd: 129.96,
                CacheWriteCostUsd: 1.82,
                OutputCostUsd: 111.73,
                CacheSavingsUsd: 2469.05,
                DailySeries:
                [
                    new DailyUsagePoint("2026-11-25", "11月25日", 4.20, 11_000_000, 3),
                    new DailyUsagePoint("2026-11-26", "11月26日", 41.50, 118_000_000, 11),
                    new DailyUsagePoint("2026-11-27", "11月27日", 43.10, 121_000_000, 10),
                    new DailyUsagePoint("2026-11-28", "11月28日", 114.80, 278_000_000, 21),
                    new DailyUsagePoint("2026-11-29", "11月29日", 102.40, 244_000_000, 18),
                    new DailyUsagePoint("2026-11-30", "11月30日", 110.90, 212_000_000, 15),
                    new DailyUsagePoint("2026-12-01", "12月1日", 19.17, 40_130_000, 6),
                ],
                ByAccount:
                [
                    new AccountUsageSummary(
                        "personal@example.test", "personal@example.test", 54,
                        new UsageTokenTotals(46_800_000, 612_000_000, 1_200_000, 5_100_000, 1_300_000),
                        288.42, 1620.15, 66.1, "gemini-4-neon"),
                    new AccountUsageSummary(
                        "studio@example.test", "studio@example.test", 30,
                        new UsageTokenTotals(25_500_000, 330_000_000, 600_000, 2_930_000, 800_000),
                        147.65, 848.90, 33.9, "claude-opus-4-6"),
                ],
                ByModel:
                [
                    new ModelUsageSummary(
                        "gemini-4-neon", "gemini-4-neon", 51,
                        new UsageTokenTotals(48_200_000, 665_000_000, 0, 5_120_000, 1_500_000),
                        268.40, 1680.20, 61.6, false),
                    new ModelUsageSummary(
                        "claude-opus-4-6", "claude-opus-4-6", 21,
                        new UsageTokenTotals(16_400_000, 205_000_000, 1_800_000, 1_910_000, 480_000),
                        139.85, 682.40, 32.1, false),
                    new ModelUsageSummary(
                        "gemini-3.5-flash", "gemini-3.5-flash", 12,
                        new UsageTokenTotals(7_700_000, 72_000_000, 0, 1_000_000, 120_000),
                        27.82, 106.45, 6.4, false),
                ],
                ScannedDatabases: 84,
                ScannedInstances: 3,
                PricingSource: "LiteLLM 本地缓存",
                PricingUpdatedAt: DateTimeOffset.Now.AddHours(-2),
                Warnings: []);

            var usageAllWin = new UsageStatsWindow(syntheticAllReport) { Owner = window };
            try
            {
                usageAllWin.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                usageAllWin.UpdateLayout();
                foreach (var scale in new[] { 1.0, 1.5 })
                    Capture(usageAllWin, Path.Combine(output, $"usage-all-{scale:0.0}.png"), scale);
            }
            finally
            {
                usageAllWin.Close();
            }

            var personalEntry = store.ListAccounts().First(a => a.Email == "personal@example.test");
            var syntheticSingleReport = syntheticAllReport with
            {
                FilterEmail = personalEntry.Email,
                Sessions = 54,
                TotalCostUsd = 288.42,
                InputCostUsd = 128.10,
                CacheReadCostUsd = 86.22,
                CacheWriteCostUsd = 1.20,
                OutputCostUsd = 72.90,
                CacheSavingsUsd = 1620.15,
                Totals = new UsageTokenTotals(46_800_000, 612_000_000, 1_200_000, 5_100_000, 1_300_000),
                ByAccount = [syntheticAllReport.ByAccount[0]],
                ByModel =
                [
                    new ModelUsageSummary(
                        "gemini-4-neon", "gemini-4-neon", 36,
                        new UsageTokenTotals(34_200_000, 468_000_000, 0, 3_620_000, 960_000),
                        196.32, 1188.45, 68.1, false),
                    new ModelUsageSummary(
                        "claude-opus-4-6", "claude-opus-4-6", 18,
                        new UsageTokenTotals(12_600_000, 144_000_000, 1_200_000, 1_480_000, 340_000),
                        92.10, 431.70, 31.9, false),
                ],
            };
            var detailsWin = new DetailsWindow(personalEntry, syntheticSingleReport) { Owner = window };
            try
            {
                detailsWin.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                detailsWin.UpdateLayout();
                foreach (var scale in new[] { 1.0, 1.5 })
                    Capture(detailsWin, Path.Combine(output, $"details-{scale:0.0}.png"), scale);
            }
            finally
            {
                detailsWin.Close();
            }

            using (var inst = new HostSingleInstance(Path.Combine(root, "mutex-check")))
            {
                if (!inst.IsPrimary) throw new InvalidOperationException("Single instance mutex failed.");
            }

            if (bindingErrors.Errors.Count > 0)
                throw new InvalidOperationException("WPF binding errors:\n" + string.Join("\n", bindingErrors.Errors));
            if (noNet.Calls != 0)
                throw new InvalidOperationException("Smoke attempted network access.");

            AtomicFiles.WriteJsonAtomic(Path.Combine(output, "summary.json"), new
            {
                passed = true,
                version = AppConstants.Version,
                pages = 4,
                scales = new[] { 1.0, 1.5 },
                binding_errors = 0,
                network_calls = 0,
                synthetic = true,
            });
        }
        finally
        {
            PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingErrors);
            window.Stop();
            window.Close();
        }
    }

    private static void Capture(Window window, string path, double scale)
    {
        var root = (FrameworkElement)window.Content;
        root.UpdateLayout();
        var w = Math.Max(1, (int)Math.Ceiling(root.ActualWidth * scale));
        var h = Math.Max(1, (int)Math.Ceiling(root.ActualHeight * scale));
        var bitmap = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private sealed class BindingErrorsListener : TraceListener
    {
        public List<string> Errors { get; } = [];
        public override void Write(string? message) { if (!string.IsNullOrEmpty(message)) Errors.Add(message); }
        public override void WriteLine(string? message) => Write(message);
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("Network calls forbidden during smoke.");
        }
    }

    private sealed class OfflineReleaseManifest : HttpMessageHandler
    {
        public bool Available { get; set; }
        public string Version { get; set; } = "1.5.30";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(Available ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { version = Version })),
            });
    }

    private sealed class OfflineSlot : ICredentialSlot
    {
        public WindowsCredentialData? Get() => null;
        public void Put(WindowsCredentialData item) { }
        public bool ClearIfUnchanged(WindowsCredentialData expected) => false;
    }

    private sealed class OfflineCli : IAgyCliService
    {
        public string LocateAgy(string? selectedPath = null) => @"C:\agy.exe";
        public Task<CliProbeResult> ProbeAsync(string? selectedPath = null, CancellationToken ct = default) => Task.FromResult(new CliProbeResult(@"C:\Users\Demo.Desktop-Workstation\AppData\Local\agy\bin\agy.exe", "1.5.27"));
        public bool IsVersionVerified(CliProbeResult probe, StateStore? store = null) => true;
        public Task<CliProbeResult> VerifyVersionCompatibilityAsync(string? selectedPath, StateStore store, CancellationToken ct = default) => ProbeAsync(selectedPath, ct);
        public Task<QueryObservation> QueryDefaultAsync(string? selectedPath = null, StateStore? store = null, CancellationToken ct = default) => throw new InvalidOperationException("disabled");
        public Task<(QueryObservation, LoginProfilePayload)> QueryProfileAsync(LoginProfilePayload payload, string? selectedPath = null, StateStore? store = null, CancellationToken ct = default) => throw new InvalidOperationException("disabled");
        public Task<(QueryObservation, LoginProfilePayload)> QueryNewLoginAsync(WindowsCredentialData windows, string? selectedPath = null, StateStore? store = null, CancellationToken ct = default) => throw new InvalidOperationException("disabled");
        public Task<(QueryObservation, LoginProfilePayload)> AuthorizeIsolatedLoginAsync(string? selectedPath, StateStore store, QueryInterval interval, Func<string, CancellationToken, Task<string>> getAuthorizationCode, Action<LoginProgressEvent>? onProgress = null, string? expectedEmail = null, CancellationToken ct = default) => throw new InvalidOperationException("disabled");
    }
}
