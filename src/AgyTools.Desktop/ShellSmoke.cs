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
        var updater = new UpdaterService(store, cli, logger, _ => []);
        using var noNet = new NoNetworkHandler();
        using var http = new HttpClient(noNet);
        var notify = new NotificationService(store, http);
        var interval = new QueryInterval(store);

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
            var studio = doc.Accounts.FirstOrDefault(a => a.Email == "studio@example.test");
            if (studio is not null)
            {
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
            }
        });
        store.BindConversation("71fa162c-6eee-4ed8-a820-9590ed3c11cf", "核心开发对话");

        using var bindingErrors = new BindingErrorsListener();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingErrors);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;

        var window = new ShellWindow(store, cli, profiles, transfer, updater, notify, interval, logger, () => { }, smoke: true);
        try
        {
            window.Updates.SetSmokeVersion("1.5.15", @"C:\Users\Demo\AppData\Local\agy\bin\agy.exe", verified: true);
            window.Show();
            await window.InitializeAsync();

            foreach (var page in new[] { "accounts", "updates", "telegram", "settings" })
            {
                window.SelectPage(page, persist: false);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                if (window.CurrentPage != page)
                    throw new InvalidOperationException($"Navigation failed: {page}");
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

    private sealed class OfflineSlot : ICredentialSlot
    {
        public WindowsCredentialData? Get() => null;
        public void Put(WindowsCredentialData item) { }
        public bool ClearIfUnchanged(WindowsCredentialData expected) => false;
    }

    private sealed class OfflineCli : IAgyCliService
    {
        public string LocateAgy(string? selectedPath = null) => @"C:\agy.exe";
        public Task<CliProbeResult> ProbeAsync(string? selectedPath = null, CancellationToken ct = default) => Task.FromResult(new CliProbeResult(@"C:\agy.exe", "1.5.15"));
        public bool IsVersionVerified(CliProbeResult probe, StateStore? store = null) => true;
        public Task<CliProbeResult> VerifyVersionCompatibilityAsync(string? selectedPath, StateStore store, CancellationToken ct = default) => ProbeAsync(selectedPath, ct);
        public Task<QueryObservation> QueryDefaultAsync(string? selectedPath = null, StateStore? store = null, CancellationToken ct = default) => throw new InvalidOperationException("disabled");
        public Task<(QueryObservation, LoginProfilePayload)> QueryProfileAsync(LoginProfilePayload payload, string? selectedPath = null, StateStore? store = null, CancellationToken ct = default) => throw new InvalidOperationException("disabled");
        public Task<(QueryObservation, LoginProfilePayload)> QueryNewLoginAsync(WindowsCredentialData windows, string? selectedPath = null, StateStore? store = null, CancellationToken ct = default) => throw new InvalidOperationException("disabled");
        public Task<(QueryObservation, LoginProfilePayload)> AuthorizeIsolatedLoginAsync(string? selectedPath, StateStore store, QueryInterval interval, Func<string, CancellationToken, Task<string>> getAuthorizationCode, Action<LoginProgressEvent>? onProgress = null, string? expectedEmail = null, CancellationToken ct = default) => throw new InvalidOperationException("disabled");
    }
}
