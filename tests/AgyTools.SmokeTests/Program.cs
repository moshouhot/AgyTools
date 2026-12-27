using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgyTools.Cli;
using AgyTools.Core.Models;
using AgyTools.Core.Services;

namespace AgyTools.SmokeTests;

internal static class Program
{
    private const string EmailA = "first@example.test";
    private const string EmailB = "studio@example.test";
    private const string EmailC = "third@example.test";
    private const string DemoCid = "71fa162c-6eee-4ed8-a820-9590ed3c11cf";

    private static int _passed;

    public static async Task<int> Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "AgyTools-CSharpTests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            await Run("WinDpapi roundtrip & entropy isolation", TestDpapiAsync);
            await Run("SafeLogger redaction & daily log", () => TestSafeLoggerAsync(root));
            await Run("Quota parser, identity extraction, eligibility classification", TestQuotaParsingAsync);
            await Run("QueryInterval 15s pacing, failure spacing, cancellation & cross-process sync", () => TestQueryIntervalAsync(root));
            await Run("Raw plaintext managed profiles, legacy DPAPI auto-conversion & export", () => TestProfilesAsync(root));
            await Run("Crash-safe switch, rollback, recovery lock, restore & abandon (incl. P1-02 token renewal)", () => TestSwitchAndRecoveryAsync(root));
            await Run("Full account zip export/import (raw JSON logins + snapshots) & zip-slip guard", () => TestTransferAsync(root));
            await Run("Updater running-process guard & status classification", () => TestUpdaterAsync(root));
            await Run("Telegram DPAPI creds, Stop contract, event-bound turn key (P2-01), unknown-first dedupe & workspace hooks", () => TestTelegramAndHooksAsync(root));
            await Run("QuotaAlertTracker depletion, recovery & no spam", TestQuotaAlertsAsync);
            await Run("English AI CLI contract, strict arg validation (P1-03) & unified removal (P1-04)", () => TestCliContractAsync(root));
            await Run("Legacy Python SQLite migration (P1-01: accounts, active+previous logins, bindings, settings)", () => TestLegacyPythonMigrationAsync(root));
            await Run("AutoRefreshPolicy visibility & toggle gate (P2-02)", TestAutoRefreshPolicyAsync);
            await Run("QuotaCachePolicy reset-aware expiry, 60s default gap & batch circuit-breaker", () => TestRefreshTimingPolicyAsync(root));
            await Run("Switch process guard: Antigravity Desktop & agy.exe detection + force-restart", TestSwitchProcessGuardAndAntigravityRestartAsync);
            await Run("UsageStatsService: isolated T3 SQLite+Protobuf scan, Union-Find dedupe, same-email merge & tiered pricing", () => TestUsageStatsServiceAsync(root));
            await Run("QuotaValueEstimator: self-calibration, same-tier peer pooling, weekly cap & reset persistence", () => TestQuotaValueEstimationAsync(root));
            await Run("AccountNote: sanitization, persistence, undo restore, zip export/import & CLI output", () => TestAccountNotesAsync(root));
            await Run("Unified/legacy dual-slot WindowsCredentialSlot & cross-slot SwitchAsync + rollback", () => TestUnifiedCredentialSlotAndSwitchAsync(root));
            await Run("Fast login --status identity parser", TestLoginStatusParserAsync);
            await Run("AccountOrder: ComputeMovedOrder, ReorderAccounts, MoveAccount, current_first switch, undo & CLI output", () => TestAccountOrderPersistenceAsync(root));
            await Run("SkipStarterAutoRefresh: Antigravity Starter tier detection & preference persistence", () => TestSkipStarterAutoRefreshAsync(root));

            Console.WriteLine($"ALL {_passed} C# SMOKE TESTS PASSED.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"TEST FAILED: {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task Run(string name, Func<Task> test)
    {
        await test();
        _passed++;
        Console.WriteLine($"PASS: {name}");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("Assertion failed: " + msg);
    }

    private static LoginProfilePayload Sample(string email, int gen = 1, string? refreshToken = null, string? accessToken = null) => new()
    {
        Format = AppConstants.WindowsLoginFormat,
        Email = email,
        Windows = new WindowsCredentialData
        {
            Persist = 2,
            User = "fixture",
            Data = JsonSerializer.Serialize(new
            {
                token = new
                {
                    refresh_token = refreshToken ?? $"synthetic-{email}-{gen}",
                    access_token = accessToken ?? $"access-{email}-{gen}",
                },
                fixture_email = email,
                generation = gen,
            }),
        },
    };

    private static Task TestDpapiAsync()
    {
        var secret = System.Text.Encoding.UTF8.GetBytes("{\"token\":{\"refresh_token\":\"demo-本机\"}}");
        var ent = System.Text.Encoding.UTF8.GetBytes("agy-test-entropy");
        var cipher = WinDpapi.Protect(secret, ent);
        Assert(!System.Text.Encoding.UTF8.GetString(cipher).Contains("demo-"), "ciphertext leaked plaintext");
        var plain = WinDpapi.Unprotect(cipher, ent);
        Assert(plain.SequenceEqual(secret), "dpapi roundtrip mismatch");
        var threw = false;
        try { WinDpapi.Unprotect(cipher, System.Text.Encoding.UTF8.GetBytes("wrong")); }
        catch (DomainException) { threw = true; }
        Assert(threw, "wrong entropy must fail");
        return Task.CompletedTask;
    }

    private static Task TestSafeLoggerAsync(string root)
    {
        var dir = Path.Combine(root, "logs");
        using var logger = new SafeLogger(dir);
        var jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwMTIzNDU2Nzg5MCJ9.abcdefghijklm";
        var msg = $"user alice@example.test refresh_token={jwt} https://accounts.google.com/v3/signin?code=secret99";
        logger.Info(msg);
        var text = File.ReadAllText(logger.LogPath);
        Assert(!text.Contains("alice@example.test"), "raw email leaked");
        Assert(text.Contains(SafeLogger.EmailFingerprint("alice@example.test")), "missing email fingerprint");
        Assert(!text.Contains(jwt), "jwt leaked");
        Assert(!text.Contains("secret99"), "url query secret leaked");
        return Task.CompletedTask;
    }

    private static Task TestQuotaParsingAsync()
    {
        var report =
            "Gemini Models\tWeekly Limit Remaining\t99.56%\t2026-11-29T17:09:29Z\r\n" +
            "\x1b[32mClaude and GPT models\x1b[0m\tFive Hour Limit Remaining\t0%\r\n" +
            "Gemini 4 Argon\tGemini 4 Argon Weekly Limit\t100%\t2026-11-30T18:10:00Z\r\n" +
            "Invalid\tWeekly Limit\t101%\r\n";
        var parsed = AgyCliService.ParseQuotaReport(report);
        Assert(parsed.Count == 3, "expected 3 valid quota buckets");
        Assert(Math.Abs((parsed["gemini-weekly"].RemainingFraction ?? -1) - 0.9956) < 0.0001, "fraction mismatch");
        Assert(parsed["3p-5h"].RemainingFraction == 0.0, "0% must be preserved");
        Assert(parsed["gemini-argon-wtu-weekly"].RemainingFraction == 1.0, "argon bucket mismatch");

        var log = "I1123 01:09:24.592206       1 server_oauth.go:226] OAuth: authenticated successfully as first@example.test\n";
        Assert(AgyCliService.ExtractAuthenticatedEmail(log) == EmailA, "identity parse failed");
        Assert(AgyCliService.ExtractAuthenticatedEmail(log + log.Replace(EmailA, EmailB)) is null, "ambiguous identity must be rejected");

        var (qErr, vUrl) = AgyCliService.ClassifyQuotaFailure(
            "Eligibility check failed: not eligible for Antigravity. Verify your account: https://accounts.google.com/v3/signin/continue?x=1",
            false, 1);
        Assert(qErr == "usage_verification_required" && vUrl == "https://accounts.google.com/v3/signin/continue?x=1", "eligibility parse failed");
        var (rlErr, _) = AgyCliService.ClassifyQuotaFailure("HTTP 429 RESOURCE_EXHAUSTED: Too Many Requests", false, 1);
        Assert(rlErr == "usage_rate_limited", "rate limit error must classify as usage_rate_limited");
        Assert(!AgyCliService.IsAllowedVerificationUrl("https://evil.example/verify"), "evil URL must be rejected");
        Assert(AgyCliService.IsAllowedAuthorizationUrl("https://accounts.google.com/o/oauth2/auth?client_id=1"), "valid oauth url");
        Assert(!AgyCliService.IsAllowedAuthorizationUrl("https://accounts.google.com.evil/o/oauth2/auth?a=1"), "evil oauth url");
        var realCli = new AgyCliService();
        Assert(realCli.IsVersionVerified(new CliProbeResult(@"C:\agy.exe", "1.5.16")), "1.5.16 must be supported by default without version gating");
        Assert(realCli.IsVersionVerified(new CliProbeResult(@"C:\agy.exe", "2.0.0")), "future AGY versions must be supported by default");

        // Official ACP authenticate response tier parsing
        Assert(AgyCliService.ParseAcpTierResponse(
            "{\"jsonrpc\":\"2.0\",\"result\":{\"_meta\":{\"antigravity\":{\"tier\":{\"name\":\"Google AI Pro\",\"id\":\"g1-pro-tier\"}}}},\"id\":2}") == "Google AI Pro",
            "ACP tier name parse failed");
        Assert(AgyCliService.ParseAcpTierResponse(
            "{\"jsonrpc\":\"2.0\",\"result\":{\"_meta\":{\"antigravity\":{\"tier\":{\"id\":\"free-tier\"}}}},\"id\":2}") == "free-tier",
            "ACP tier id fallback failed");
        Assert(AgyCliService.ParseAcpTierResponse("{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":1}") is null,
            "ACP response without tier must return null");
        Assert(AgyCliService.ParseAcpTierResponse("not-json") is null, "malformed ACP line must return null");
        return Task.CompletedTask;
    }

    private static async Task TestQueryIntervalAsync(string root)
    {
        var now = 100.0;
        var waits = new List<double>();
        var interval = new QueryInterval(
            store: null, gapSeconds: 15.0,
            monotonicClock: () => now,
            delayAsync: (span, ct) => { ct.ThrowIfCancellationRequested(); waits.Add(span.TotalSeconds); now += span.TotalSeconds; return Task.CompletedTask; });

        await interval.RunAsync(_ => { now += 5; return Task.FromResult(1); });
        now += 4;
        await interval.RunAsync(_ => Task.FromResult(2));
        Assert(waits.Count == 1 && Math.Abs(waits[0] - 11.0) < 0.01, "expected 11s wait");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = false;
        try { await interval.RunAsync(_ => Task.FromResult(3), cancellationToken: cts.Token); }
        catch (DomainException ex) when (ex.Code == "usage_cancelled") { cancelled = true; }
        Assert(cancelled, "cancelled query must throw usage_cancelled");

        // Cross-process sync via StateStore
        var store = new StateStore(new AppPaths(Path.Combine(root, "qi-state")));
        var wall = 1000.0;
        store.MarkQueryFinishedUnix(wall - 10.0);
        var waits2 = new List<double>();
        var shared = new QueryInterval(
            store, 15.0, monotonicClock: () => 0.0, wallUnixClock: () => wall,
            delayAsync: (span, ct) => { waits2.Add(span.TotalSeconds); return Task.CompletedTask; });
        await shared.RunAsync(_ => Task.FromResult(0));
        Assert(waits2.Count == 1 && Math.Abs(waits2[0] - 5.0) < 0.01, "cross-process 5s wait expected");
    }

    private static Task TestProfilesAsync(string root)
    {
        var paths = new AppPaths(Path.Combine(root, "prof-state"), Path.Combine(root, "prof-bak"));
        var store = new StateStore(paths);
        using var logger = new SafeLogger(paths.LogsDirectory);
        var slot = new FakeSlot(Sample(EmailA).Windows);
        var cli = new FakeCli(slot);
        var svc = new ProfileService(store, cli, slot, logger);

        svc.SaveProfile(Sample(EmailA), imported: true);
        Assert(!svc.IsProtectedOnDisk(EmailA), "managed profile must be stored as raw plaintext JSON");
        var files = Directory.GetFiles(paths.LoginsDirectory, "*.json");
        Assert(files.Length == 1 && File.ReadAllText(files[0]).Contains("synthetic-first"), "raw plaintext JSON expected on disk");
        Assert(svc.Load(EmailA).Equals(Sample(EmailA)), "raw plaintext load mismatch");

        // Legacy DPAPI profile transparent read + automatic normalization back to raw plaintext JSON
        var legacyIdent = "0123456789abcdef0123456789abcdef";
        var legacyPath = Path.Combine(paths.LoginsDirectory, legacyIdent + ".json");
        var plainBytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Sample(EmailB), AtomicFiles.JsonIndented));
        var dpapiBytes = WinDpapi.Protect(plainBytes, System.Text.Encoding.UTF8.GetBytes("agytools.managed-profile.v1"));
        AtomicFiles.WriteJsonAtomic(legacyPath, new
        {
            format = AppConstants.DpapiProfileFormat,
            version = 1,
            email = EmailB,
            dpapi = Convert.ToBase64String(dpapiBytes),
        });
        store.Mutate(d =>
        {
            d.Accounts.Add(new AccountEntry { Email = EmailB, Alias = "Legacy", FirstSeen = StateStore.NowStamp() });
            d.Profiles[EmailB] = new ProfileIndexEntry { Email = EmailB, Active = legacyIdent };
        });
        Assert(svc.IsProtectedOnDisk(EmailB), "legacy DPAPI file should be detected as protected");
        Assert(svc.Load(EmailB).Equals(Sample(EmailB)), "legacy DPAPI profile must still be readable");
        Assert(svc.NormalizeStoredProfilesToPlaintext() == 1, "normalization should convert 1 legacy DPAPI profile");
        Assert(!svc.IsProtectedOnDisk(EmailB) && svc.Load(EmailB).Equals(Sample(EmailB)), "normalized profile must be raw plaintext and valid");

        // Export stays raw plaintext JSON
        var exp = Path.Combine(root, "export-a.json");
        svc.ExportProfile(EmailA, exp);
        Assert(ProfileService.ReadExternalProfileFile(exp).Equals(Sample(EmailA)), "exported profile unreadable");

        // Auto-save must still work even if legacy state.json had AutoSaveProfile = false
        store.Mutate(d =>
        {
            d.Preferences.AutoSaveProfile = false;
            d.Accounts.Add(new AccountEntry { Email = EmailC, Alias = "Third", FirstSeen = StateStore.NowStamp() });
        });
        var sampleC = Sample(EmailC);
        slot.Put(sampleC.Windows);
        Assert(svc.SaveProfile(sampleC, auto: true, verifySourceSlot: true), "auto-save must succeed despite legacy auto_save_profile=false");
        Assert(svc.Load(EmailC).Equals(sampleC), "auto-saved profile mismatch");
        return Task.CompletedTask;
    }

    private static async Task TestSwitchAndRecoveryAsync(string root)
    {
        var paths = new AppPaths(Path.Combine(root, "sw-state"), Path.Combine(root, "sw-bak"));
        var store = new StateStore(paths);
        using var logger = new SafeLogger(paths.LogsDirectory);
        var slot = new FakeSlot(Sample(EmailA).Windows);
        var cli = new FakeCli(slot);
        var svc = new ProfileService(store, cli, slot, logger);
        svc.SaveProfile(Sample(EmailB), imported: true);

        // Clean roundtrip A -> B -> A
        var obsB = await svc.SwitchAsync(EmailB, EmailA);
        Assert(obsB.Email == EmailB && svc.InspectRecovery() is null, "switch A->B failed");
        var obsA = await svc.SwitchAsync(EmailA, EmailB);
        Assert(obsA.Email == EmailA && svc.InspectRecovery() is null, "switch B->A failed");

        // Rollback when target verification fails cleanly
        cli.ForceWrongEmail = EmailC;
        var reverted = false;
        try { await svc.SwitchAsync(EmailB, EmailA); }
        catch (DomainException ex) when (ex.Code == "switch_reverted") { reverted = true; }
        cli.ForceWrongEmail = null;
        Assert(reverted && slot.Get()!.Equals(Sample(EmailA).Windows) && svc.InspectRecovery() is null, "clean revert failed");

        // Unverified failure leaves durable recovery transaction & blocks further switches
        cli.ResetCalls();
        cli.FailAfterCalls = 1;
        var unverified = false;
        try { await svc.SwitchAsync(EmailB, EmailA); }
        catch (DomainException ex) when (ex.Code == "switch_unverified") { unverified = true; }
        cli.FailAfterCalls = null;
        Assert(unverified, "expected switch_unverified");

        var notice = svc.InspectRecovery(checkLiveSlot: true);
        Assert(notice is not null && notice.PreviousEmail == EmailA && notice.TargetEmail == EmailB && notice.CanRestore, "recovery notice missing");

        var blocked = false;
        try { await svc.SwitchAsync(EmailB, EmailA); }
        catch (DomainException ex) when (ex.Code == "switch_recovery_pending") { blocked = true; }
        Assert(blocked, "switch must be blocked while recovery pending");

        var restoredObs = await svc.RestoreRecoveryAsync(notice!.Id);
        Assert(restoredObs.Email == EmailA && svc.InspectRecovery() is null, "recovery restore failed");

        // P1-02 Case 1: Source access-token renewal during CaptureCurrentAsync must NOT abort switch
        cli.OnQueryDefault = () =>
        {
            var cur = slot.Get();
            if (cur is not null && cur.Data.Contains("access-first@example.test-1"))
            {
                slot.Put(Sample(EmailA, gen: 1, refreshToken: $"synthetic-{EmailA}-1", accessToken: "access-first-renewed-1").Windows);
            }
        };
        var obsAfterSrcRenew = await svc.SwitchAsync(EmailB, EmailA);
        cli.OnQueryDefault = null;
        Assert(obsAfterSrcRenew.Email == EmailB && svc.InspectRecovery() is null, "P1-02 source access-token renewal should succeed");
        Assert(svc.Load(EmailA).Windows.Data.Contains("access-first-renewed-1"), "P1-02 renewed source token should be persisted");
        await svc.SwitchAsync(EmailA, EmailB);

        // P1-02 Case 2: Target access-token renewal followed by verification timeout -> leaves recoverable transaction (NOT severe),
        // and user RestoreRecoveryAsync succeeds!
        cli.ResetCalls();
        cli.FailAfterCalls = 1; // call 1 captures source A; call 2 verifies target B (renews B then times out); rollback call 3 also fails
        cli.OnQueryDefault = () =>
        {
            var cur = slot.Get();
            if (cur is not null && cur.Data.Contains($"synthetic-{EmailB}-1") && cur.Data.Contains("access-studio@example.test-1"))
            {
                slot.Put(Sample(EmailB, gen: 1, refreshToken: $"synthetic-{EmailB}-1", accessToken: "access-studio-renewed-timeout").Windows);
            }
        };
        var unverifiedRenew = false;
        try { await svc.SwitchAsync(EmailB, EmailA); }
        catch (DomainException ex) when (ex.Code == "switch_unverified") { unverifiedRenew = true; }
        cli.FailAfterCalls = null;
        cli.OnQueryDefault = null;
        Assert(unverifiedRenew, "P1-02 expected switch_unverified after renewed target timeout");

        var noticeRenew = svc.InspectRecovery(checkLiveSlot: true);
        Assert(noticeRenew is not null && noticeRenew.State == "pending" && noticeRenew.CanRestore,
            "P1-02 renewed target must be recognized as pending (not severe)");
        var restoredRenew = await svc.RestoreRecoveryAsync(noticeRenew!.Id);
        Assert(restoredRenew.Email == EmailA && svc.InspectRecovery() is null, "P1-02 RestoreRecoveryAsync must succeed after target token renewal");

        // P1-02 Case 3: True concurrent external overwrite by a third account (EmailC) MUST still be rejected!
        cli.ResetCalls();
        cli.FailAfterCalls = 1;
        var unverifiedThird = false;
        try { await svc.SwitchAsync(EmailB, EmailA); }
        catch (DomainException ex) when (ex.Code == "switch_unverified") { unverifiedThird = true; }
        cli.FailAfterCalls = null;
        Assert(unverifiedThird, "expected switch_unverified before concurrent test");
        slot.Put(Sample(EmailC, gen: 99).Windows); // third account overwrote slot externally
        var noticeThird = svc.InspectRecovery(checkLiveSlot: true);
        Assert(noticeThird is not null && noticeThird.State == "severe", "true concurrent overwrite must be marked severe");
        var refused = false;
        try { await svc.RestoreRecoveryAsync(noticeThird!.Id); }
        catch (DomainException ex) when (ex.Code == "backup_changed") { refused = true; }
        Assert(refused, "true concurrent overwrite must be refused by RestoreRecoveryAsync");
        svc.AbandonRecovery(noticeThird!.Id);
    }

    private static Task TestTransferAsync(string root)
    {
        var paths = new AppPaths(Path.Combine(root, "tr-src"), Path.Combine(root, "tr-bak"));
        var store = new StateStore(paths);
        using var logger = new SafeLogger(paths.LogsDirectory);
        var slot = new FakeSlot(null);
        var cli = new FakeCli(slot);
        var prof = new ProfileService(store, cli, slot, logger);
        var tr = new TransferService(store, prof);

        prof.SaveProfile(Sample(EmailA), imported: true);
        prof.SaveProfile(Sample(EmailB), imported: true);
        store.RenameAccount(EmailA, "主账号");
        store.RecordDefaultObservation(new QueryObservation
        {
            Email = EmailA,
            QuotaReady = true,
            Snapshot = new QuotaSnapshot
            {
                CapturedAt = DateTimeOffset.UtcNow.ToString("O"),
                Quota = new() { ["gemini-weekly"] = new QuotaBucket { RemainingFraction = 0.8 } },
            },
        });

        var zipPath = Path.Combine(root, "accounts.zip");
        var exp = tr.ExportAccountsZip(zipPath);
        Assert(exp.Accounts == 2 && exp.Profiles == 2 && exp.Snapshots == 1, "accounts export counts");

        var info = TransferService.InspectAccountsZip(zipPath);
        Assert(info.Accounts == 2 && info.Profiles == 2, "accounts inspect mismatch");

        var destPaths = new AppPaths(Path.Combine(root, "tr-dest"), Path.Combine(root, "tr-dest-bak"));
        var destStore = new StateStore(destPaths);
        using var destLog = new SafeLogger(destPaths.LogsDirectory);
        var destProf = new ProfileService(destStore, cli, slot, destLog);
        var destTr = new TransferService(destStore, destProf);
        var imp = destTr.ImportAccountsZip(zipPath);
        Assert(imp.AccountsAdded == 2 && imp.ProfilesAdded == 2 && imp.SnapshotsImported == 1, "accounts import counts");
        Assert(!destProf.IsProtectedOnDisk(EmailA) && destProf.Load(EmailA).Equals(Sample(EmailA)), "imported raw profile mismatch");

        // Importing a newer archive overwrites matching email by default (CodexTools semantics)
        prof.SaveProfile(Sample(EmailA, gen: 2), imported: true, overwriteImported: true);
        var zipPath2 = Path.Combine(root, "accounts-v2.zip");
        tr.ExportAccountsZip(zipPath2);
        var imp2 = destTr.ImportAccountsZip(zipPath2);
        Assert(imp2.ProfilesUpdated == 1 && destProf.Load(EmailA).Equals(Sample(EmailA, gen: 2)), "import must overwrite matching email by default");

        // Keep-existing opt-out preserves newer profile
        var impKeep = destTr.ImportAccountsZip(zipPath, overwriteProfiles: false);
        Assert(impKeep.ProfilesSkipped == 2 && destProf.Load(EmailA).Equals(Sample(EmailA, gen: 2)), "keep-existing should preserve existing profile");

        // Zip-slip guard
        var evil = Path.Combine(root, "evil.zip");
        using (var z = ZipFile.Open(evil, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("../escape.txt");
            using var s = new StreamWriter(e.Open());
            s.Write("bad");
        }
        var rejected = false;
        try { TransferService.InspectAccountsZip(evil); }
        catch (DomainException ex) when (ex.Code == "invalid_bundle") { rejected = true; }
        Assert(rejected, "zip-slip must be rejected");
        return Task.CompletedTask;
    }

    private static async Task TestUpdaterAsync(string root)
    {
        var paths = new AppPaths(Path.Combine(root, "upd-state"));
        var store = new StateStore(paths);
        using var logger = new SafeLogger(paths.LogsDirectory);
        var cli = new FakeCli(new FakeSlot(null));
        var updater = new UpdaterService(store, cli, logger, _ => [new RunningProcessInfo(9999, "agy.exe", @"C:\agy.exe")]);
        var rec = await updater.RunOfficialUpdateAsync();
        Assert(rec.Status == "busy" && rec.RunningPids is [9999], "updater must report busy when agy.exe running");

        var status = HttpStatusCode.OK;
        const string published = "1.5.30";
        var body = "{\"version\":\"" + published + "\"}";
        using var handler = new ManifestFixtureHandler(request =>
        {
            var expectedPlatform = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "windows_arm64" : "windows_amd64";
            Assert(request.Method == HttpMethod.Get &&
                   request.RequestUri?.AbsolutePath == $"/manifests/{expectedPlatform}.json",
                "version check must read the official manifest for the host architecture");
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        });
        using var http = new HttpClient(handler);
        var checker = new UpdaterService(store, cli, logger, releaseClient: http);
        Assert(await checker.CheckAvailableUpdateAsync("1.5.9") == new AgyUpdateAvailability("update_available", published),
            "the available version must be compared numerically");
        Assert(await checker.CheckAvailableUpdateAsync(published + "+local") == new AgyUpdateAvailability("up_to_date", published),
            "same release with build metadata must be up to date");
        Assert(await checker.CheckAvailableUpdateAsync("1.5.31") == new AgyUpdateAvailability("local_newer", published),
            "an older manifest must not be offered as an update");
        status = HttpStatusCode.ServiceUnavailable;
        Assert(await checker.CheckAvailableUpdateAsync("1.5.27") == new AgyUpdateAvailability("unavailable"),
            "an unavailable release feed must not be interpreted as up to date");
        status = HttpStatusCode.OK;
        body = "{}";
        Assert(await checker.CheckAvailableUpdateAsync("1.5.27") == new AgyUpdateAvailability("unavailable"),
            "a manifest without a release version must not be treated as an update");
    }

    private sealed class ManifestFixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private static async Task TestTelegramAndHooksAsync(string root)
    {
        var paths = new AppPaths(Path.Combine(root, "tg-state"));
        var store = new StateStore(paths);
        store.BindConversation(DemoCid, "核心重构");
        store.Mutate(d => d.Preferences.TelegramEnabled = true);

        var sentCount = 0;
        var svc = new NotificationService(store, customSender: (msg, _) =>
        {
            sentCount++;
            Assert(msg.Contains("核心重构") && !msg.Contains("SECRET"), "privacy leak in telegram message");
            throw new DeliveryException("unknown", "simulated timeout");
        });

        svc.Credentials.Save("123456:ABC-def_789", "-10012345");
        Assert(svc.Credentials.IsConfigured(), "creds not configured");
        Assert(!File.ReadAllText(Path.Combine(paths.TelegramDirectory, "credentials.json")).Contains("ABC-def_789"), "bot token leaked on disk");

        var txFile = Path.Combine(root, "transcript.jsonl");
        File.WriteAllText(txFile, "{\"turn\":1}\n");
        var evt = new JsonObject
        {
            ["conversationId"] = DemoCid,
            ["terminationReason"] = "NO_TOOL_CALL",
            ["fullyIdle"] = true,
            ["continuationActive"] = false,
            ["sessionId"] = "sess-1",
            ["executionNum"] = 1,
            ["transcriptPath"] = txFile,
            ["lastUserInput"] = "SECRET_PROMPT",
        };
        var r1 = await svc.HandleStopAsync(evt, send: true);
        Assert(r1["status"]?.GetValue<string>() == "unknown" && sentCount == 1, "first attempt should record unknown");
        var r2 = await svc.HandleStopAsync(evt, send: true);
        Assert(r2["reason"]?.GetValue<string>() == "already_attempted" && sentCount == 1, "unknown must NEVER auto-retry");

        // P2-01: Delayed replay of Turn 1 AFTER Turn 2 is appended to transcript MUST STILL be deduplicated!
        File.AppendAllText(txFile, "{\"turn\":2}\n");
        var svcOk = new NotificationService(store, customSender: (_, _) => { sentCount++; return Task.FromResult(555L); });
        var rLateReplay = await svcOk.HandleStopAsync(evt, send: true);
        Assert(rLateReplay["status"]?.GetValue<string>() == "ignored" &&
               rLateReplay["reason"]?.GetValue<string>() == "already_attempted" &&
               sentCount == 1,
            "P2-01 delayed replay after transcript growth must NOT duplicate-notify");

        // P2-01: Distinct real Turn 2 in same session (executionNum=2) sends cleanly once
        var evtTurn2 = (JsonObject)evt.DeepClone();
        evtTurn2["executionNum"] = 2;
        var r3 = await svcOk.HandleStopAsync(evtTurn2, send: true);
        Assert(r3["status"]?.GetValue<string>() == "sent" && r3["message_id"]?.GetValue<long>() == 555L && sentCount == 2,
            "P2-01 distinct turn 2 should send once");

        // P2-C: Resumed conversation with new sessionId and executionNum=1 MUST NOT be dropped (no 漏发)!
        var evtResumed = (JsonObject)evt.DeepClone();
        evtResumed["sessionId"] = "sess-2";
        evtResumed["executionNum"] = 1;
        var rResumed = await svcOk.HandleStopAsync(evtResumed, send: true);
        Assert(rResumed["status"]?.GetValue<string>() == "sent" && sentCount == 3,
            "P2-C resumed session with executionNum=1 must not collide or drop notification");

        // P2-C: Bare executionNum WITHOUT sessionId/turnId/timestamp cannot prove uniqueness across resume -> preview_only!
        var evtBareExec = new JsonObject
        {
            ["conversationId"] = DemoCid,
            ["terminationReason"] = "NO_TOOL_CALL",
            ["fullyIdle"] = true,
            ["executionNum"] = 1,
            ["transcriptPath"] = txFile,
        };
        var rBareSend = await svcOk.HandleStopAsync(evtBareExec, send: true);
        Assert(rBareSend["status"]?.GetValue<string>() == "ignored" &&
               rBareSend["reason"]?.GetValue<string>() == "unstable_turn_key" &&
               sentCount == 3,
            "P2-C bare executionNum must not auto-send (would risk collision on conversation resume)");
        var rBarePreview = await svcOk.HandleStopAsync(evtBareExec, send: false);
        Assert(rBarePreview["status"]?.GetValue<string>() == "preview_only",
            "P2-C bare executionNum should return preview_only in preview mode");

        // P2-01: Event lacking any stable turn identity is preview-only, NEVER auto-sends
        var evtUnstable = new JsonObject
        {
            ["conversationId"] = DemoCid,
            ["terminationReason"] = "NO_TOOL_CALL",
            ["fullyIdle"] = true,
            ["transcriptPath"] = txFile,
        };
        var rUnstableSend = await svcOk.HandleStopAsync(evtUnstable, send: true);
        Assert(rUnstableSend["status"]?.GetValue<string>() == "ignored" &&
               rUnstableSend["reason"]?.GetValue<string>() == "unstable_turn_key" &&
               sentCount == 3,
            "P2-01 unstable turn key must never auto-send");
        var rUnstablePreview = await svcOk.HandleStopAsync(evtUnstable, send: false);
        Assert(rUnstablePreview["status"]?.GetValue<string>() == "preview_only",
            "P2-01 unstable turn key should return preview_only in preview mode");

        // Workspace hook install, backup, preserve sibling, uninstall
        var ws = Path.Combine(root, "ws");
        var agents = Path.Combine(ws, ".agents");
        Directory.CreateDirectory(agents);
        var hooksPath = Path.Combine(agents, "hooks.json");
        File.WriteAllText(hooksPath, "{\"other-hook\":{\"PostToolUse\":[]}}\n");
        var inst = WorkspaceHookManager.ApplyInstall(ws, paths.RootDirectory, @"C:\AgyTools.exe");
        Assert(inst["installed"]?.GetValue<bool>() == true && File.Exists(inst["backup"]?.GetValue<string>()), "hook install/backup failed");
        var saved = JsonNode.Parse(File.ReadAllText(hooksPath)) as JsonObject;
        Assert(saved!.ContainsKey("other-hook") && saved.ContainsKey(AppConstants.HookName), "hook merge failed");
        var un = WorkspaceHookManager.ApplyUninstall(ws);
        Assert(un["removed"]?.GetValue<bool>() == true, "hook uninstall failed");
        var after = JsonNode.Parse(File.ReadAllText(hooksPath)) as JsonObject;
        Assert(after!.ContainsKey("other-hook") && !after.ContainsKey(AppConstants.HookName), "hook uninstall damaged sibling");
    }

    private static Task TestQuotaAlertsAsync()
    {
        var tracker = new QuotaAlertTracker();
        QuotaSnapshot Snap(double f) => new() { Quota = new() { ["gemini-5h"] = new() { RemainingFraction = f } } };
        tracker.SeedSnapshot(EmailA, Snap(0.5));
        Assert(tracker.EvaluateSnapshot(EmailA, Snap(0.5)).Count == 0, "no change -> no alert");
        var dep = tracker.EvaluateSnapshot(EmailA, Snap(0.0));
        Assert(dep.Count == 1 && dep[0].IsDepleted, "0% must trigger depletion");
        Assert(tracker.EvaluateSnapshot(EmailA, Snap(0.0)).Count == 0, "repeated 0% must not spam");
        var inc = tracker.EvaluateSnapshot(EmailA, Snap(1.0));
        Assert(inc.Count == 1 && inc[0].IsIncreased, "recovery must trigger increase");
        return Task.CompletedTask;
    }

    private static async Task TestCliContractAsync(string root)
    {
        var stateDir = Path.Combine(root, "cli-state");
        var slot = new FakeSlot(Sample(EmailA).Windows);
        var cli = new FakeCli(slot);

        async Task<(int Code, string Out, string Err)> Exec(string[] args, string? input = null)
        {
            var swOut = new StringWriter();
            var swErr = new StringWriter();
            var srIn = new StringReader(input ?? "");
            var full = new[] { "--state-dir", stateDir }.Concat(args).ToArray();
            var rc = await CliRunner.RunAsync(full, swOut, swErr, srIn, cli, slot);
            return (rc, swOut.ToString().Trim(), swErr.ToString().Trim());
        }

        var (rc1, out1, err1) = await Exec(["probe"]);
        Assert(rc1 == 0 && err1 == "" && JsonNode.Parse(out1)!["version"]!.GetValue<string>() == "1.5.15", "cli probe failed");

        var (rc2, out2, _) = await Exec(["account-add", EmailA, "Primary"]);
        Assert(rc2 == 0 && JsonNode.Parse(out2)!["email"]!.GetValue<string>() == EmailA, "cli account-add failed");

        var (rcBad, _, errBad) = await Exec(["account-add", "not-an-email", "Bad"]);
        Assert(rcBad == 2 && errBad.StartsWith("invalid_email:"), "invalid email should exit 2 with English error");

        var (rc3, out3, _) = await Exec(["profile-save", "--expect-email", EmailA]);
        Assert(rc3 == 0 && JsonNode.Parse(out3)!["updated"]!.GetValue<bool>(), "cli profile-save failed");

        var cliZip = Path.Combine(root, "cli-accounts.zip");
        var (rcExp, outExp, _) = await Exec(["accounts-export", cliZip]);
        Assert(rcExp == 0 && JsonNode.Parse(outExp)!["profiles"]!.GetValue<int>() == 1, "cli accounts-export failed");

        var cliDest = Path.Combine(root, "cli-state-dest");
        var swOutDest = new StringWriter();
        var swErrDest = new StringWriter();
        var rcImp = await CliRunner.RunAsync(["--state-dir", cliDest, "accounts-import", cliZip], swOutDest, swErrDest, new StringReader(""), cli, slot);
        Assert(rcImp == 0 && JsonNode.Parse(swOutDest.ToString())!["profiles_added"]!.GetValue<int>() == 1, "cli accounts-import zip failed");

        var (rcHook, outHook, _) = await Exec(["hook-stop"],
            JsonSerializer.Serialize(new { conversationId = DemoCid, terminationReason = "NO_TOOL_CALL", fullyIdle = true, executionNum = 1 }));
        Assert(rcHook == 0 && JsonNode.Parse(outHook)!["decision"]!.GetValue<string>() == "stop", "cli hook-stop failed");

        // P1-03: Misspelled option (--emial), extra positional, missing value MUST exit 2 BEFORE calling AGY!
        cli.ResetCalls();
        var (rcTypo, outTypo, errTypo) = await Exec(["refresh-usage", "--emial", EmailB]);
        Assert(rcTypo == 2 && string.IsNullOrEmpty(outTypo) && errTypo.StartsWith("invalid_arguments:") && cli.Calls == 0,
            "P1-03 misspelled --emial must exit 2 without invoking AGY");
        var (rcExtra, _, errExtra) = await Exec(["refresh-usage", EmailB]);
        Assert(rcExtra == 2 && errExtra.StartsWith("invalid_arguments:") && cli.Calls == 0,
            "P1-03 unexpected positional arg must exit 2 without invoking AGY");
        var (rcMissingVal, _, errMissingVal) = await Exec(["refresh-usage", "--email"]);
        Assert(rcMissingVal == 2 && errMissingVal.StartsWith("invalid_arguments:") && cli.Calls == 0,
            "P1-03 missing option value must exit 2 without invoking AGY");

        // P2-B: Global --state-dir MUST NOT swallow a following option flag (--version, --help, --tray)
        foreach (var badFlag in new[] { "--version", "--help", "--tray" })
        {
            var swO = new StringWriter();
            var swE = new StringWriter();
            var rcBadDir = await CliRunner.RunAsync(["--state-dir", badFlag], swO, swE, new StringReader(""), cli, slot);
            Assert(rcBadDir == 2 && swE.ToString().StartsWith("invalid_arguments:"),
                $"P2-B --state-dir {badFlag} must exit 2 instead of swallowing flag");
        }

        // P2-D (v1.2.2): Duplicate --state-dir with --tray MUST route to CLI and fail with exit code 2!
        var dirA = Path.Combine(root, "dup-a");
        var dirB = Path.Combine(root, "dup-b");
        Assert(CliRunner.ShouldRouteToCli(["--state-dir", dirA, "--state-dir", dirB, "--tray"]),
            "P2-D duplicate --state-dir with --tray must route to CLI");
        Assert(CliRunner.ShouldRouteToCli(["--tray", "--state-dir", dirA, "--state-dir", dirB]),
            "P2-D --tray followed by duplicate --state-dir must route to CLI");
        Assert(CliRunner.ShouldRouteToCli(["--state-dir", dirA, "--state-dir", dirB]),
            "P2-D duplicate --state-dir without --tray must route to CLI");
        Assert(CliRunner.ShouldRouteToCli(["--state-dir", "--tray"]),
            "P2-D --state-dir --tray must route to CLI");
        Assert(CliRunner.ShouldRouteToCli(["--output", dirA]),
            "P2-D --output without --smoke must route to CLI");
        Assert(!CliRunner.ShouldRouteToCli(["--state-dir", dirA, "--tray"]),
            "valid single --state-dir with --tray must stay GUI");
        Assert(!CliRunner.ShouldRouteToCli(["--tray", "--state-dir", dirA]),
            "valid --tray with single --state-dir must stay GUI");
        Assert(!CliRunner.ShouldRouteToCli(["--smoke", "--output", dirA]),
            "valid --smoke --output must stay GUI");
        {
            var swO = new StringWriter();
            var swE = new StringWriter();
            var rcDupTray = await CliRunner.RunAsync(["--state-dir", dirA, "--state-dir", dirB, "--tray"], swO, swE, new StringReader(""), cli, slot);
            Assert(rcDupTray == 2 && swE.ToString().StartsWith("invalid_arguments:"),
                "P2-D duplicate --state-dir + --tray must exit 2 via CliRunner");
        }

        // Valid refresh-usage paths continue working
        var (rcRefDef, outRefDef, _) = await Exec(["refresh-usage"]);
        Assert(rcRefDef == 0 && JsonNode.Parse(outRefDef)!["email"]!.GetValue<string>() == EmailA && cli.Calls == 1,
            "valid default refresh-usage failed");
        var (rcRefEmail, outRefEmail, _) = await Exec(["refresh-usage", "--email", EmailA]);
        Assert(rcRefEmail == 0 && JsonNode.Parse(outRefEmail)!["email"]!.GetValue<string>() == EmailA,
            "valid --email refresh-usage failed");

        // P1-04 + P1-C: Deletion failure when previous file is locked MUST roll back active file cleanly (never losing active login!)
        var jsonV2 = Path.Combine(root, "a-v2.json");
        AtomicFiles.WriteJsonAtomic(jsonV2, Sample(EmailA, gen: 2));
        var (rcImp2, _, _) = await Exec(["accounts-import", jsonV2]);
        Assert(rcImp2 == 0, "importing gen2 profile failed");
        var loginsDir = Path.Combine(stateDir, "logins");
        var loginsBefore = Directory.GetFiles(loginsDir, "*.json");
        Assert(loginsBefore.Length == 2, "expected active + previous login files before account-remove");

        var stSnap = new StateStore(new AppPaths(stateDir)).ReadSnapshot();
        var prevIdent = stSnap.Profiles[EmailA].Previous!;
        var prevFilePath = Path.Combine(loginsDir, prevIdent + ".json");
        using (var lockStream = new FileStream(prevFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (rcLockedRem, _, errLockedRem) = await Exec(["account-remove", EmailA]);
            Assert(rcLockedRem == 1 && errLockedRem.StartsWith("profile_io:"),
                "P1-C locked previous file must fail honestly with profile_io");
        }
        // Verify Active profile was rolled back and is STILL readable & intact after failed removal!
        var checkStore = new StateStore(new AppPaths(stateDir));
        using var checkLog = new SafeLogger(checkStore.Paths.LogsDirectory);
        var checkProf = new ProfileService(checkStore, cli, slot, checkLog);
        Assert(checkProf.Load(EmailA).Equals(Sample(EmailA, gen: 2)),
            "P1-C active managed login must remain 100% intact after failed removal rollback");
        Assert(Directory.GetFiles(loginsDir, "*.json").Length == 2,
            "P1-C both login files must remain intact after rollback");

        // P1-D (v1.2.2): Interrupted removal after staging files to .deleting-*.tmp MUST recover on restart!
        {
            var activeIdent = stSnap.Profiles[EmailA].Active;
            var activeFilePath = Path.Combine(loginsDir, activeIdent + ".json");
            var stagedActive = Path.Combine(loginsDir, $".deleting-{Guid.NewGuid():N}-{activeIdent}.json.tmp");
            var stagedPrev = Path.Combine(loginsDir, $".deleting-{Guid.NewGuid():N}-{prevIdent}.json.tmp");
            File.Move(activeFilePath, stagedActive);
            File.Move(prevFilePath, stagedPrev);
            Assert(Directory.GetFiles(loginsDir, "*.json").Length == 0, "expected both profile files staged");

            // Simulate process restart via CLI: startup recovers both staged files back to their original paths!
            var (rcAfterCrash, outAfterCrash, errAfterCrash) = await Exec(["profile-list"]);
            Assert(rcAfterCrash == 0 && string.IsNullOrEmpty(errAfterCrash), $"P1-D restart after staged crash failed: {errAfterCrash}");
            Assert(JsonNode.Parse(outAfterCrash)!["profiles"]!.AsArray().Count == 1, "P1-D profile index must survive staged crash");
            Assert(File.Exists(activeFilePath) && File.Exists(prevFilePath),
                "P1-D restart must restore both active and previous staged profile files");
            Assert(Directory.GetFiles(loginsDir, ".deleting-*.tmp").Length == 0,
                "P1-D no .deleting-*.tmp files should remain after recovery");
            Assert(checkProf.Load(EmailA).Equals(Sample(EmailA, gen: 2)) && checkProf.Load(EmailA, previous: true).Equals(Sample(EmailA, gen: 1)),
                "P1-D recovered active and previous payloads must match originals");

            // Also verify self-healing directly in Checkout/Load without going through CLI startup:
            var stagedActive2 = Path.Combine(loginsDir, $".deleting-{Guid.NewGuid():N}-{activeIdent}.json.tmp");
            File.Move(activeFilePath, stagedActive2);
            Assert(checkProf.Load(EmailA).Equals(Sample(EmailA, gen: 2)) && File.Exists(activeFilePath),
                "P1-D ProfileService.Load must self-heal staged active profile");

            // Also verify committed orphan cleanup (crash AFTER state.json committed, BEFORE File.Delete):
            var orphanIdent = Guid.NewGuid().ToString("N");
            var orphanStaged = Path.Combine(loginsDir, $".deleting-{Guid.NewGuid():N}-{orphanIdent}.json.tmp");
            File.WriteAllText(orphanStaged, "{\"orphaned\":true}\n");
            var cleanRes = checkProf.RecoverStagedRemovals();
            Assert(cleanRes.Restored == 0 && cleanRes.Cleaned == 1 && !File.Exists(orphanStaged),
                "P1-D committed orphan staged file must be deleted on recovery");

            // Also verify locked staged file causes account-remove to fail honestly with profile_io
            // (never mutating state.json or leaving plaintext files behind on a false "success"),
            // and retrying after unlock cleanly removes BOTH files + index!
            var stagedActive3 = Path.Combine(loginsDir, $".deleting-{Guid.NewGuid():N}-{activeIdent}.json.tmp");
            File.Move(activeFilePath, stagedActive3);
            using (var lockStaged = new FileStream(stagedActive3, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var (rcLockedStaged, _, errLockedStaged) = await Exec(["account-remove", EmailA]);
                Assert(rcLockedStaged == 1 && errLockedStaged.StartsWith("profile_io:"),
                    "v1.2.2 locked staged file must fail account-remove with profile_io instead of false success");
                var snapStill = new StateStore(new AppPaths(stateDir)).ReadSnapshot();
                Assert(snapStill.Accounts.Any(a => a.Email.Equals(EmailA, StringComparison.OrdinalIgnoreCase)) &&
                       snapStill.Profiles.ContainsKey(EmailA),
                    "v1.2.2 failed removal on locked staged file must keep state.json intact");
                Assert(File.Exists(prevFilePath) && File.Exists(stagedActive3),
                    "v1.2.2 failed removal on locked staged file must preserve both profile files");
            }
        }

        // Once unlocked (starting from the staged-crash state), account-remove cleanly deletes BOTH files + index while leaving live slot untouched!
        var slotBeforeRemove = slot.Get();
        var (rcRem, outRem, _) = await Exec(["account-remove", EmailA]);
        Assert(rcRem == 0, "cli account-remove failed");
        var remJson = JsonNode.Parse(outRem)!;
        Assert(remJson["removed"]!.GetValue<bool>() && remJson["profile_removed"]!.GetValue<bool>() && remJson["files_deleted"]!.GetValue<int>() == 2,
            "P1-04 account-remove should report profile_removed=true and files_deleted=2");
        var (rcAccAfter, outAccAfter, _) = await Exec(["accounts"]);
        Assert(rcAccAfter == 0 && JsonNode.Parse(outAccAfter)!["accounts"]!.AsArray().Count == 0, "P1-04 accounts list not cleared");
        var (rcProfAfter, outProfAfter, _) = await Exec(["profile-list"]);
        Assert(rcProfAfter == 0 && JsonNode.Parse(outProfAfter)!["profiles"]!.AsArray().Count == 0, "P1-04 profile-list still contained removed account");
        Assert(Directory.GetFiles(loginsDir, "*.json").Length == 0 && Directory.GetFiles(loginsDir, ".deleting-*.tmp").Length == 0,
            "P1-04 plaintext login and staged files must all be deleted on disk");
        Assert(slot.Get()!.Equals(slotBeforeRemove), "P1-04 live system credential must remain untouched");
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2(byte[] filenameUtf8, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_exec(IntPtr db, byte[] sqlUtf8, IntPtr cb, IntPtr arg, out IntPtr errMsg);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close(IntPtr db);

    private static void ExecSqlite(IntPtr db, string sql)
    {
        var rc = sqlite3_exec(db, Encoding.UTF8.GetBytes(sql + "\0"), IntPtr.Zero, IntPtr.Zero, out _);
        Assert(rc == 0, $"sqlite3_exec failed ({rc}): {sql}");
    }

    private static async Task TestLegacyPythonMigrationAsync(string root)
    {
        // Build an authentic synthetic Python v1.0.0 live directory (prototype.sqlite3 + DPAPI active & previous logins + bindings + settings)
        var pyDir = Path.Combine(root, "py-legacy-live");
        var pyLogins = Path.Combine(pyDir, "logins");
        Directory.CreateDirectory(pyLogins);
        var dbPath = Path.Combine(pyDir, "prototype.sqlite3");

        var activeA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var prevA = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var activeB = "cccccccccccccccccccccccccccccccc";

        // Write DPAPI-wrapped active + previous for EmailA and plaintext for EmailB
        void WriteDpapiFile(string ident, LoginProfilePayload payload)
        {
            var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, AtomicFiles.JsonIndented));
            var cipher = WinDpapi.Protect(plain, Encoding.UTF8.GetBytes("agytools.managed-profile.v1"));
            AtomicFiles.WriteJsonAtomic(Path.Combine(pyLogins, ident + ".json"), new
            {
                format = AppConstants.DpapiProfileFormat,
                email = payload.Email,
                dpapi = Convert.ToBase64String(cipher),
            });
        }
        WriteDpapiFile(prevA, Sample(EmailA, gen: 1));
        WriteDpapiFile(activeA, Sample(EmailA, gen: 2));
        AtomicFiles.WriteJsonAtomic(Path.Combine(pyLogins, activeB + ".json"), Sample(EmailB, gen: 1));
        // P2-A: Python stores manually selected agy.exe path in agy-path.txt
        File.WriteAllText(Path.Combine(pyDir, "agy-path.txt"), @"C:\CustomAgy\bin\agy.exe" + "\n");

        var snapAJson = JsonSerializer.Serialize(new QuotaSnapshot
        {
            CapturedAt = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O"),
            PlanTier = "Google AI Pro",
            Quota = new() { ["gemini-weekly"] = new QuotaBucket { RemainingFraction = 0.91 } },
        });

        var openRc = sqlite3_open_v2(Encoding.UTF8.GetBytes(dbPath + "\0"), out var db, 0x00000006, IntPtr.Zero);
        Assert(openRc == 0 && db != IntPtr.Zero, "failed to create synthetic legacy sqlite3 DB");
        try
        {
            ExecSqlite(db, "CREATE TABLE accounts(email TEXT PRIMARY KEY, alias TEXT NOT NULL, snapshot TEXT, first_seen TEXT);");
            ExecSqlite(db, "CREATE TABLE metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);");
            ExecSqlite(db, "CREATE TABLE login_profiles(email TEXT PRIMARY KEY, active TEXT NOT NULL, previous TEXT);");
            ExecSqlite(db, "CREATE TABLE bindings(conversation TEXT PRIMARY KEY, alias TEXT NOT NULL);");
            ExecSqlite(db, $"INSERT INTO accounts VALUES('{EmailA}', '主账号', '{snapAJson.Replace("'", "''")}', '2026-11-23T01:00:00Z');");
            ExecSqlite(db, $"INSERT INTO accounts VALUES('{EmailB}', '工作室', NULL, '2026-11-23T02:00:00Z');");
            ExecSqlite(db, $"INSERT INTO login_profiles VALUES('{EmailA}', '{activeA}', '{prevA}');");
            ExecSqlite(db, $"INSERT INTO login_profiles VALUES('{EmailB}', '{activeB}', NULL);");
            ExecSqlite(db, $"INSERT INTO bindings VALUES('{DemoCid}', '旧库绑定');");
            ExecSqlite(db, "INSERT INTO metadata VALUES('setting:minimize_to_tray', 'on');");
            ExecSqlite(db, "INSERT INTO metadata VALUES('setting:auto_refresh_minutes', '12');");
            ExecSqlite(db, "INSERT INTO metadata VALUES('setting:order_mode', 'current_first');");
            ExecSqlite(db, "INSERT INTO metadata VALUES('setting:telegram_enabled', 'on');");
            ExecSqlite(db, $"INSERT INTO metadata VALUES('profiles:intended', '{EmailA}');");
        }
        finally
        {
            _ = sqlite3_close(db);
        }

        // Case 1: Pointing C# CLI directly at the legacy Python directory via --state-dir auto-migrates everything!
        var slot = new FakeSlot(null);
        var cli = new FakeCli(slot);
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        var rc = await CliRunner.RunAsync(["--state-dir", pyDir, "accounts"], swOut, swErr, new StringReader(""), cli, slot);
        Assert(rc == 0, $"P1-01 CLI accounts against legacy dir failed: {swErr}");
        var accDoc = JsonNode.Parse(swOut.ToString())!;
        var arr = accDoc["accounts"]!.AsArray();
        Assert(arr.Count == 2, $"P1-01 expected 2 migrated accounts, got {arr.Count}");
        Assert(arr[0]!["has_profile"]!.GetValue<bool>() && arr[0]!["has_previous_profile"]!.GetValue<bool>(),
            "P1-01 active + previous profiles must both migrate");
        Assert(File.Exists(dbPath), "P1-01 original prototype.sqlite3 must remain intact");

        // Case 2: P1-A locked profile does NOT mark migration complete; unlocking allows automatic backfill!
        var csDir = Path.Combine(root, "cs-store-migrated");
        var csPaths = new AppPaths(csDir, legacyPythonDirectory: pyDir);
        var csStore = new StateStore(csPaths);
        using var csLog = new SafeLogger(csPaths.LogsDirectory);
        var csProf = new ProfileService(csStore, cli, slot, csLog);

        var lockedActivePath = Path.Combine(pyLogins, activeA + ".json");
        using (var holdLock = new FileStream(lockedActivePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var mPartial = LegacyPythonMigrationService.MigrateFromDirectory(pyDir, csStore, csProf, csLog, markDefaultMigrated: true);
            Assert(mPartial.Migrated && !mPartial.Completed && mPartial.ProfilesFailed == 1 && mPartial.ProfilesAdded == 1,
                "P1-A partial migration with 1 locked profile must report Completed=false and ProfilesFailed=1");
            Assert(!csStore.ReadSnapshot().Preferences.LegacyPythonMigrated,
                "P1-A LegacyPythonMigrated must stay false while any profile failed to migrate");
        }

        // Now unlocked: re-running migration backfills EmailA (both active + previous) and marks Completed=true!
        var mDone = LegacyPythonMigrationService.MigrateFromDirectory(pyDir, csStore, csProf, csLog, markDefaultMigrated: true);
        Assert(mDone.Completed && mDone.ProfilesFailed == 0 && mDone.ProfilesAdded == 1 && mDone.PreviousProfilesAdded == 1,
            "P1-A retry after unlock must backfill missed active + previous profiles");
        Assert(csStore.ReadSnapshot().Preferences.LegacyPythonMigrated,
            "P1-A LegacyPythonMigrated must become true once all profiles succeed");
        Assert(!csProf.IsProtectedOnDisk(EmailA) && csProf.Load(EmailA).Equals(Sample(EmailA, gen: 2)),
            "P1-01 migrated active profile must be raw plaintext and match gen 2");
        Assert(!csProf.IsProtectedOnDisk(EmailA, previous: true) && csProf.Load(EmailA, previous: true).Equals(Sample(EmailA, gen: 1)),
            "P1-01 migrated previous profile must be raw plaintext and match gen 1");
        var prefs = csStore.ReadSnapshot().Preferences;
        Assert(prefs.MinimizeToTray && prefs.AutoRefreshMinutes == 12 && prefs.OrderMode == "current_first" && prefs.TelegramEnabled,
            "P1-01 migrated settings mismatch");
        Assert(prefs.SelectedCliPath == @"C:\CustomAgy\bin\agy.exe",
            "P2-A legacy agy-path.txt must be migrated to SelectedCliPath");

        // Case 3: P1-B explicitly removed account MUST NOT be resurrected when migration is re-run!
        csProf.RemoveAccountComplete(EmailB);
        var mAfterRemove = LegacyPythonMigrationService.MigrateFromDirectory(pyDir, csStore, csProf, csLog, markDefaultMigrated: true);
        Assert(mAfterRemove.Completed && mAfterRemove.AccountsAdded == 0 && mAfterRemove.ProfilesAdded == 0 && mAfterRemove.ProfilesFailed == 0,
            "P1-B repeated migration must not resurrect removed account or mark it failed");
        Assert(!csStore.ListAccounts().Any(a => a.Email.Equals(EmailB, StringComparison.OrdinalIgnoreCase)),
            "P1-B removed account was resurrected in accounts list");
        Assert(!csProf.ListProfilesWithPreviousFlag().ContainsKey(EmailB),
            "P1-B removed account profile was resurrected in profiles list");

        // Case 4: P1 (v1.2.2) Locking ONLY legacy previous profile -> retry while locked MUST still fail,
        // and retry after unlock MUST backfill Previous and mark Completed=true + version 2!
        var prevOnlyDir = Path.Combine(root, "cs-store-prev-lock");
        var prevOnlyPaths = new AppPaths(prevOnlyDir, legacyPythonDirectory: pyDir);
        var prevOnlyStore = new StateStore(prevOnlyPaths);
        using var prevOnlyLog = new SafeLogger(prevOnlyPaths.LogsDirectory);
        var prevOnlyProf = new ProfileService(prevOnlyStore, cli, slot, prevOnlyLog);
        var lockedPrevPath = Path.Combine(pyLogins, prevA + ".json");
        using (var holdPrevLock = new FileStream(lockedPrevPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var mPrev1 = LegacyPythonMigrationService.MigrateFromDirectory(pyDir, prevOnlyStore, prevOnlyProf, prevOnlyLog, markDefaultMigrated: true);
            Assert(mPrev1.Migrated && !mPrev1.Completed && mPrev1.ProfilesAdded == 2 && mPrev1.PreviousProfilesAdded == 0 && mPrev1.ProfilesFailed == 1,
                "v1.2.2 lock-previous-only run 1 must import active profiles, report Completed=false and ProfilesFailed=1");
            Assert(!prevOnlyStore.ReadSnapshot().Preferences.LegacyPythonMigrated &&
                   prevOnlyStore.ReadSnapshot().Preferences.LegacyPythonMigrationVersion == 0,
                "v1.2.2 LegacyPythonMigrated must stay false when only previous profile was locked");
            Assert(prevOnlyProf.Load(EmailA).Equals(Sample(EmailA, gen: 2)),
                "v1.2.2 active profile should already be readable while previous awaits unlock");

            // Retry via MigrateIfNeeded while previous is STILL locked: must NOT skip and falsely mark completed!
            var mPrevStillLocked = LegacyPythonMigrationService.MigrateIfNeeded(prevOnlyStore, prevOnlyProf, prevOnlyLog);
            Assert(mPrevStillLocked.Migrated && !mPrevStillLocked.Completed && mPrevStillLocked.ProfilesFailed == 1,
                "v1.2.2 retry while previous is still locked must still fail and NOT mark completed");
            Assert(!prevOnlyStore.ReadSnapshot().Preferences.LegacyPythonMigrated,
                "v1.2.2 retry while previous is still locked must keep LegacyPythonMigrated=false");
        }
        // Now previous is unlocked: MigrateIfNeeded must backfill previous without clobbering active!
        var mPrevFixed = LegacyPythonMigrationService.MigrateIfNeeded(prevOnlyStore, prevOnlyProf, prevOnlyLog);
        Assert(mPrevFixed.Migrated && mPrevFixed.Completed && mPrevFixed.ProfilesAdded == 0 &&
               mPrevFixed.PreviousProfilesAdded == 1 && mPrevFixed.ProfilesFailed == 0,
            "v1.2.2 retry after unlocking previous must backfill previous and complete cleanly");
        Assert(prevOnlyStore.ReadSnapshot().Preferences.LegacyPythonMigrated &&
               prevOnlyStore.ReadSnapshot().Preferences.LegacyPythonMigrationVersion == LegacyPythonMigrationService.CurrentMigrationVersion,
            "v1.2.2 completed migration must persist CurrentMigrationVersion");
        Assert(prevOnlyProf.Load(EmailA).Equals(Sample(EmailA, gen: 2)) &&
               prevOnlyProf.Load(EmailA, previous: true).Equals(Sample(EmailA, gen: 1)),
            "v1.2.2 both active (gen 2) and backfilled previous (gen 1) must be readable");
        var mPrevNoOp = LegacyPythonMigrationService.MigrateIfNeeded(prevOnlyStore, prevOnlyProf, prevOnlyLog);
        Assert(!mPrevNoOp.Migrated && mPrevNoOp.Completed,
            "v1.2.2 subsequent MigrateIfNeeded must be a no-op once CurrentMigrationVersion completed");

        // Case 5: P1 (v1.2.2) Upgrading from a v1.2.0 partially-migrated store with false LegacyPythonMigrated=true
        // (version=0, missing previous for EmailA, missing active for EmailB? -> test both missing active & missing prev,
        // plus missing agy-path.txt, while respecting an explicitly removed account)!
        var v120Dir = Path.Combine(root, "cs-store-v120-partial");
        var v120Paths = new AppPaths(v120Dir, legacyPythonDirectory: pyDir);
        var v120Store = new StateStore(v120Paths);
        using var v120Log = new SafeLogger(v120Paths.LogsDirectory);
        var v120Prof = new ProfileService(v120Store, cli, slot, v120Log);
        // Simulate v1.2.0 partial state: EmailA only has active (missing previous), EmailB was explicitly removed,
        // SelectedCliPath was NOT migrated from agy-path.txt, and v1.2.0 falsely set LegacyPythonMigrated=true with version=0.
        v120Prof.SaveProfile(Sample(EmailA, gen: 2), imported: true);
        v120Store.Mutate(doc =>
        {
            doc.RemovedEmails.Add(EmailB);
            doc.SkipAutoEmails.Add(EmailB);
            doc.Preferences.LegacyPythonMigrated = true;
            doc.Preferences.LegacyPythonMigrationVersion = 0; // v1.2.0 did not write a migration version
            doc.Preferences.LegacyPythonMigrationSource = pyDir;
            doc.Preferences.SelectedCliPath = null;
        });

        // Subcase 5a: If previous is STILL locked during v1.2.0 upgrade, false LegacyPythonMigrated=true must be cleared!
        using (var holdPrevV120 = new FileStream(lockedPrevPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var mUpFail = LegacyPythonMigrationService.MigrateIfNeeded(v120Store, v120Prof, v120Log);
            Assert(mUpFail.Migrated && !mUpFail.Completed && mUpFail.ProfilesFailed == 1,
                "v1.2.2 upgrading v1.2.0 store with locked previous must attempt repair and report incomplete");
            Assert(!v120Store.ReadSnapshot().Preferences.LegacyPythonMigrated &&
                   v120Store.ReadSnapshot().Preferences.LegacyPythonMigrationVersion == 0,
                "v1.2.2 must clear false v1.2.0 LegacyPythonMigrated=true when repair is still blocked");
        }

        // Subcase 5b: Once unlocked, MigrateIfNeeded automatically repairs missing previous + agy-path.txt,
        // sets version=2, and does NOT resurrect removed EmailB!
        var mUpOk = LegacyPythonMigrationService.MigrateIfNeeded(v120Store, v120Prof, v120Log);
        Assert(mUpOk.Migrated && mUpOk.Completed && mUpOk.PreviousProfilesAdded == 1 && mUpOk.ProfilesFailed == 0,
            "v1.2.2 upgrading v1.2.0 store after unlock must backfill missed previous profile");
        var v120PrefsAfter = v120Store.ReadSnapshot().Preferences;
        Assert(v120PrefsAfter.LegacyPythonMigrated &&
               v120PrefsAfter.LegacyPythonMigrationVersion == LegacyPythonMigrationService.CurrentMigrationVersion,
            "v1.2.2 upgraded store must record CurrentMigrationVersion");
        Assert(v120PrefsAfter.SelectedCliPath == @"C:\CustomAgy\bin\agy.exe",
            "v1.2.2 upgrade from v1.2.0 must repair missing agy-path.txt");
        Assert(v120Prof.Load(EmailA, previous: true).Equals(Sample(EmailA, gen: 1)),
            "v1.2.2 upgraded v1.2.0 store must now have EmailA previous profile");
        Assert(!v120Store.ListAccounts().Any(a => a.Email.Equals(EmailB, StringComparison.OrdinalIgnoreCase)) &&
               !v120Prof.ListProfilesWithPreviousFlag().ContainsKey(EmailB),
            "v1.2.2 v1.2.0 upgrade repair must NEVER resurrect explicitly removed EmailB");

        // Subcase 5c: In-place v1.2.0 legacy directory (--state-dir <pyDir>) with bogus LegacyPythonMigrated=true & missing active profile
        var inPlaceV120Dir = Path.Combine(root, "py-v120-inplace");
        Directory.CreateDirectory(Path.Combine(inPlaceV120Dir, "logins"));
        File.Copy(dbPath, Path.Combine(inPlaceV120Dir, "prototype.sqlite3"));
        File.Copy(Path.Combine(pyLogins, activeA + ".json"), Path.Combine(inPlaceV120Dir, "logins", activeA + ".json"));
        File.Copy(Path.Combine(pyLogins, prevA + ".json"), Path.Combine(inPlaceV120Dir, "logins", prevA + ".json"));
        File.Copy(Path.Combine(pyLogins, activeB + ".json"), Path.Combine(inPlaceV120Dir, "logins", activeB + ".json"));
        File.Copy(Path.Combine(pyDir, "agy-path.txt"), Path.Combine(inPlaceV120Dir, "agy-path.txt"));
        // Write a v1.2.0 state.json with LegacyPythonMigrated=true, no version, and NO profiles yet!
        AtomicFiles.WriteJsonAtomic(Path.Combine(inPlaceV120Dir, "state.json"), new StoreDocument
        {
            Accounts = [new AccountEntry { Email = EmailA, Alias = "主账号", FirstSeen = "2026-11-23T01:00:00Z" }],
            Preferences = new AppPreferences { LegacyPythonMigrated = true, LegacyPythonMigrationVersion = 0 },
        });
        var swOutInPlace = new StringWriter();
        var swErrInPlace = new StringWriter();
        var rcInPlace = await CliRunner.RunAsync(["--state-dir", inPlaceV120Dir, "accounts"], swOutInPlace, swErrInPlace, new StringReader(""), cli, slot);
        Assert(rcInPlace == 0, $"v1.2.2 in-place v1.2.0 repair via CLI failed: {swErrInPlace}");
        var inPlaceArr = JsonNode.Parse(swOutInPlace.ToString())!["accounts"]!.AsArray();
        Assert(inPlaceArr.Count == 2 &&
               inPlaceArr[0]!["has_profile"]!.GetValue<bool>() &&
               inPlaceArr[0]!["has_previous_profile"]!.GetValue<bool>() &&
               inPlaceArr[1]!["has_profile"]!.GetValue<bool>(),
            "v1.2.2 in-place v1.2.0 repair must backfill all missing active + previous profiles");

        // Case 6: P1 (v1.2.2) Two legacy DBs coexist (default %LOCALAPPDATA%\AgyTools\live AND a recorded LegacyPythonMigrationSource).
        // MigrateIfNeeded MUST resume/repair from the recorded LegacyPythonMigrationSource and NEVER let the default legacy DB hijack it!
        var defaultSiblingPyDir = Path.Combine(root, "py-default-sibling");
        var defaultSiblingLogins = Path.Combine(defaultSiblingPyDir, "logins");
        Directory.CreateDirectory(defaultSiblingLogins);
        var activeC = "dddddddddddddddddddddddddddddddd";
        AtomicFiles.WriteJsonAtomic(Path.Combine(defaultSiblingLogins, activeC + ".json"), Sample(EmailC, gen: 1));
        var siblingDbPath = Path.Combine(defaultSiblingPyDir, "prototype.sqlite3");
        var openSibRc = sqlite3_open_v2(Encoding.UTF8.GetBytes(siblingDbPath + "\0"), out var sibDb, 0x00000006, IntPtr.Zero);
        Assert(openSibRc == 0 && sibDb != IntPtr.Zero, "failed to create sibling default legacy sqlite3 DB");
        try
        {
            ExecSqlite(sibDb, "CREATE TABLE accounts(email TEXT PRIMARY KEY, alias TEXT NOT NULL, snapshot TEXT, first_seen TEXT);");
            ExecSqlite(sibDb, "CREATE TABLE login_profiles(email TEXT PRIMARY KEY, active TEXT NOT NULL, previous TEXT);");
            ExecSqlite(sibDb, $"INSERT INTO accounts VALUES('{EmailC}', '默认库独有', NULL, '2026-11-23T03:00:00Z');");
            ExecSqlite(sibDb, $"INSERT INTO login_profiles VALUES('{EmailC}', '{activeC}', NULL);");
        }
        finally
        {
            _ = sqlite3_close(sibDb);
        }

        var dualStoreDir = Path.Combine(root, "cs-store-dual-legacy");
        var dualPaths = new AppPaths(dualStoreDir, legacyPythonDirectory: defaultSiblingPyDir, isDefaultStoreDirectory: true);
        var dualStore = new StateStore(dualPaths);
        using var dualLog = new SafeLogger(dualPaths.LogsDirectory);
        var dualProf = new ProfileService(dualStore, cli, slot, dualLog);
        dualProf.SaveProfile(Sample(EmailA, gen: 2), imported: true);
        dualStore.Mutate(doc =>
        {
            doc.RemovedEmails.Add(EmailB);
            doc.SkipAutoEmails.Add(EmailB);
            doc.Preferences.LegacyPythonMigrated = true;
            doc.Preferences.LegacyPythonMigrationVersion = 0; // v1.2.0 unversioned marker
            doc.Preferences.LegacyPythonMigrationSource = pyDir; // recorded custom source (NOT defaultSiblingPyDir)
        });
        var mDual = LegacyPythonMigrationService.MigrateIfNeeded(dualStore, dualProf, dualLog);
        Assert(mDual.Migrated && mDual.Completed &&
               string.Equals(mDual.SourceDirectory, Path.GetFullPath(pyDir), StringComparison.OrdinalIgnoreCase),
            "v1.2.2 dual-legacy store must repair from recorded LegacyPythonMigrationSource, not default legacy DB");
        Assert(dualProf.Load(EmailA, previous: true).Equals(Sample(EmailA, gen: 1)),
            "v1.2.2 dual-legacy repair must backfill EmailA previous profile from recorded source");
        Assert(!dualStore.ListAccounts().Any(a => a.Email.Equals(EmailC, StringComparison.OrdinalIgnoreCase)),
            "v1.2.2 sibling default legacy DB must NOT hijack or pollute store with EmailC");
        Assert(dualStore.ReadSnapshot().Preferences.LegacyPythonMigrationVersion == LegacyPythonMigrationService.CurrentMigrationVersion,
            "v1.2.2 dual-legacy repair must advance migration version to CurrentMigrationVersion");
    }

    private static Task TestAutoRefreshPolicyAsync()
    {
        // P2-02: disabled -> never auto-refresh
        Assert(!AutoRefreshPolicy.ShouldStartAutomaticRefresh(
            autoRefreshEnabled: false, windowVisible: true, windowMinimized: false, isBusy: false, hasExpiredCache: true),
            "P2-02 disabled auto-refresh must never trigger");
        // P2-02: hidden (--tray) -> never auto-refresh
        Assert(!AutoRefreshPolicy.ShouldStartAutomaticRefresh(
            autoRefreshEnabled: true, windowVisible: false, windowMinimized: false, isBusy: false, hasExpiredCache: true),
            "P2-02 hidden (--tray) window must never auto-refresh");
        // P2-02: minimized -> never auto-refresh
        Assert(!AutoRefreshPolicy.ShouldStartAutomaticRefresh(
            autoRefreshEnabled: true, windowVisible: true, windowMinimized: true, isBusy: false, hasExpiredCache: true),
            "P2-02 minimized window must never auto-refresh");
        // P2-02: visible + enabled + expired -> auto-refresh runs
        Assert(AutoRefreshPolicy.ShouldStartAutomaticRefresh(
            autoRefreshEnabled: true, windowVisible: true, windowMinimized: false, isBusy: false, hasExpiredCache: true),
            "P2-02 visible + enabled + expired must trigger auto-refresh");
        // P2-02: visible + enabled + fresh cache -> skip
        Assert(!AutoRefreshPolicy.ShouldStartAutomaticRefresh(
            autoRefreshEnabled: true, windowVisible: true, windowMinimized: false, isBusy: false, hasExpiredCache: false),
            "P2-02 fresh cache must not auto-refresh");
        return Task.CompletedTask;
    }

    private static async Task TestRefreshTimingPolicyAsync(string root)
    {
        // Defaults: 15-minute cache lifetime & 60-second query interval gap
        Assert(new AppPreferences().AutoRefreshMinutes == 15, "default AutoRefreshMinutes should be 15");
        Assert(Math.Abs(new QueryInterval().GapSeconds - 60.0) < 0.001, "default QueryInterval gap should be 60s");

        // QuotaCachePolicy: earliest pending ResetTime (> CapturedAt) + 15s expires cache early!
        var t0 = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);
        var lifetime = TimeSpan.FromMinutes(15);
        var snapPendingReset = new QuotaSnapshot
        {
            CapturedAt = t0.ToString("O"),
            Quota = new()
            {
                ["gemini-5h"] = new() { RemainingFraction = 0.2, ResetTime = t0.AddMinutes(3).ToString("O") },
                ["gemini-weekly"] = new() { RemainingFraction = 0.8, ResetTime = t0.AddDays(4).ToString("O") },
                // Placeholder epoch timestamp (<= CapturedAt) must be ignored and NOT cause immediate expiry!
                ["3p-weekly"] = new() { RemainingFraction = 1.0, ResetTime = "1970-01-01T00:00:00Z" },
            },
        };
        var due = QuotaCachePolicy.GetSnapshotDueUtc(snapPendingReset, lifetime);
        Assert(due == t0.AddMinutes(3).AddSeconds(15), "pending reset_time must pull due time forward to reset + 15s");
        Assert(QuotaCachePolicy.IsSnapshotFresh(snapPendingReset, t0.AddMinutes(3).AddSeconds(10), lifetime),
            "cache must stay fresh before reset_time + buffer");
        Assert(!QuotaCachePolicy.IsSnapshotFresh(snapPendingReset, t0.AddMinutes(3).AddSeconds(16), lifetime),
            "cache must expire immediately after reset_time + buffer");

        // Snapshot with only far-future or placeholder/past reset times uses normal 15-minute lifetime
        var snapNormal = new QuotaSnapshot
        {
            CapturedAt = t0.ToString("O"),
            Quota = new()
            {
                ["gemini-weekly"] = new() { RemainingFraction = 0.9, ResetTime = t0.AddDays(5).ToString("O") },
                ["3p-5h"] = new() { RemainingFraction = 1.0, ResetTime = "1970-01-01T00:00:00Z" },
                ["disabled-bucket"] = new() { Disabled = true, ResetTime = t0.AddSeconds(30).ToString("O") },
            },
        };
        Assert(QuotaCachePolicy.GetSnapshotDueUtc(snapNormal, lifetime) == t0.AddMinutes(15),
            "epoch/past/disabled reset_time must not shorten normal cache lifetime");
        Assert(QuotaCachePolicy.IsSnapshotFresh(snapNormal, t0.AddMinutes(14), lifetime),
            "normal cache must stay fresh until lifetime");

        // Batch refresh circuit-breaker: stops immediately on usage_rate_limited without querying remaining accounts!
        var cbDir = Path.Combine(root, "cb-state");
        var cbStore = new StateStore(new AppPaths(cbDir));
        using var cbLog = new SafeLogger(cbStore.Paths.LogsDirectory);
        var cbSlot = new FakeSlot(null);
        var cbCli = new FakeCli(cbSlot) { ForceProfileErrorCode = "usage_rate_limited" };
        var cbProf = new ProfileService(cbStore, cbCli, cbSlot, cbLog);
        cbProf.SaveProfile(Sample(EmailA), imported: true);
        cbProf.SaveProfile(Sample(EmailB), imported: true);
        cbProf.SaveProfile(Sample(EmailC), imported: true);
        var fastInterval = new QueryInterval(gapSeconds: 0.0, delayAsync: (_, _) => Task.CompletedTask);
        var report = await cbProf.RefreshManyAsync([EmailA, EmailB, EmailC], fastInterval);
        Assert(report.AbortedReason == "usage_rate_limited" && report.Results.Count == 1 && cbCli.ProfileCalls == 1,
            $"circuit-breaker must abort after 1 rate-limited account (got results={report.Results.Count}, calls={cbCli.ProfileCalls})");
    }

    private static async Task TestSwitchProcessGuardAndAntigravityRestartAsync()
    {
        var t0 = new DateTimeOffset(2026, 11, 25, 18, 0, 0, TimeSpan.FromHours(8));
        const string desktopExe = @"C:\Users\Demo\AppData\Local\Programs\antigravity\Antigravity.exe";
        const string langServerExe = @"C:\Users\Demo\AppData\Local\Programs\antigravity\resources\bin\language_server.exe";
        const string uninstallExe = @"C:\Users\Demo\AppData\Local\Programs\antigravity\Uninstall Antigravity.exe";
        const string thirdPartyExe = @"C:\Users\Demo\AppData\Local\Antigravity Tools\antigravity_tools.exe";
        const string t3Exe = @"C:\Users\Demo\AppData\Local\Programs\t3code\T3 Code (Nightly).exe";
        const string t3AgyExe = @"C:\Users\Demo\.t3\tools\antigravity-acp\win32-x64\versions\abc\agy.exe";
        const string cliAgyExe = @"C:\Users\Demo\AppData\Local\agy\bin\agy.exe";
        const int selfPid = 14352;

        // 1. Only Antigravity Desktop running (0 agy.exe) => STILL triggers prompt & can force-restart!
        var desktopOnly = ProcessRuntimeService.Analyze(
        [
            new RawProcessEntry(19496, 1000, "explorer.exe", @"C:\Windows\explorer.exe", t0.AddHours(-5)),
            new RawProcessEntry(81234, 19496, "Antigravity.exe", desktopExe, t0),
            new RawProcessEntry(81290, 81234, "Antigravity.exe", desktopExe, t0.AddSeconds(1)),
            new RawProcessEntry(81310, 81234, "language_server.exe", langServerExe, t0.AddSeconds(2)),
        ], excludeParentPid: selfPid, excludeSelfPid: selfPid);
        Assert(!desktopOnly.HasRunningAgy, "no agy.exe present");
        Assert(desktopOnly.HasRunningAntigravityDesktop && desktopOnly.CanRestartAntigravityDesktop,
            "Antigravity Desktop must be detected and restartable");
        Assert(desktopOnly.ShouldPromptBeforeSwitch, "running Antigravity Desktop alone must prompt before switch");
        Assert(desktopOnly.AntigravityDesktopInstances.Count == 1 && desktopOnly.AntigravityDesktopInstances[0].RootPid == 81234,
            "Electron child must fold into single Antigravity root");
        Assert(desktopOnly.AntigravityDesktopInstances[0].LanguageServerPids.SequenceEqual([81310]),
            "language_server.exe must be linked to Antigravity root");

        // 2. Standalone agy.exe + T3 Code + Uninstall Antigravity + antigravity_tools => must NOT match Antigravity Desktop.
        var nonDesktop = ProcessRuntimeService.Analyze(
        [
            new RawProcessEntry(47432, 19496, "agy.exe", cliAgyExe, t0.AddDays(-2)),
            new RawProcessEntry(71472, 19496, "T3 Code (Nightly).exe", t3Exe, t0),
            new RawProcessEntry(72001, 19496, "Uninstall Antigravity.exe", uninstallExe, t0),
            new RawProcessEntry(72002, 19496, "antigravity_tools.exe", thirdPartyExe, t0),
        ], excludeParentPid: selfPid, excludeSelfPid: selfPid);
        Assert(nonDesktop.HasRunningAgy && nonDesktop.ShouldPromptBeforeSwitch, "standalone agy.exe must trigger reminder");
        Assert(!nonDesktop.HasRunningAntigravityDesktop && !nonDesktop.CanRestartAntigravityDesktop,
            "uninstaller, third-party tools, and T3 Code must not be detected as Antigravity Desktop");

        // 3. Full realistic process tree: Antigravity Desktop + helpers + language_server + Antigravity-managed agy.exe
        //    + T3 Code + T3 agy.exe + standalone agy.exe + AgyTools' own child agy.exe + PID-reused parent guard.
        var fullTree = new List<RawProcessEntry>
        {
            new(19496, 1000, "explorer.exe", @"C:\Windows\explorer.exe", t0.AddHours(-10)),
            new(selfPid, 19496, "AgyTools.exe", @"C:\Tools\AgyTools.exe", t0.AddMinutes(-20)),
            new(99001, selfPid, "agy.exe", cliAgyExe, t0.AddSeconds(-1)), // AgyTools' own child -> excluded
            new(81234, 19496, "Antigravity.exe", desktopExe, t0),
            new(81290, 81234, "Antigravity.exe", desktopExe, t0.AddSeconds(1)),
            new(81310, 81234, "language_server.exe", langServerExe, t0.AddSeconds(2)),
            new(81350, 81310, "agy.exe", cliAgyExe, t0.AddSeconds(3)), // agy spawned under Antigravity Desktop
            new(71472, 19496, "T3 Code (Nightly).exe", t3Exe, t0.AddMinutes(-5)),
            new(20252, 71472, "agy.exe", t3AgyExe, t0.AddMinutes(1)), // T3 Code agy -> must NOT be killed by Antigravity restart
            new(47432, 19496, "agy.exe", cliAgyExe, t0.AddDays(-2)), // oldest standalone agy.exe
            // PID reuse test: standalone agy started 1 day ago whose recorded ParentPid 81234 was later reused by Antigravity at t0.
            new(55736, 81234, "agy.exe", cliAgyExe, t0.AddDays(-1)),
        };

        var snap = ProcessRuntimeService.Analyze(fullTree, excludeParentPid: selfPid, excludeSelfPid: selfPid);
        Assert(snap.AgyProcesses.Count == 4, $"expected 4 external agy.exe processes, got {snap.AgyProcesses.Count}");
        Assert(snap.AgyProcesses[0].Pid == 47432 && snap.AgyProcesses[0].SourceLabel == "独立终端", "oldest standalone agy must be first");
        Assert(snap.AgyProcesses[1].Pid == 55736 && !snap.AgyProcesses[1].IsAntigravityDesktopManaged,
            "PID-reused parent must not misclassify older standalone agy as Antigravity-managed");
        Assert(snap.AgyProcesses[2].Pid == 81350 && snap.AgyProcesses[2].IsAntigravityDesktopManaged && snap.AgyProcesses[2].SourceLabel == "Antigravity Desktop",
            "agy under Antigravity Desktop must be classified as Antigravity Desktop");
        Assert(snap.AgyProcesses[3].Pid == 20252 && !snap.AgyProcesses[3].IsAntigravityDesktopManaged && snap.AgyProcesses[3].SourceLabel == "T3 Code",
            "T3 ACP agy must be labeled T3 Code and not Antigravity-managed");
        Assert(snap.StandaloneAgyCount == 3, $"expected 3 external non-Antigravity agy processes, got {snap.StandaloneAgyCount}");
        Assert(snap.RestartableAntigravityPaths.SequenceEqual([desktopExe]), "restartable Antigravity path mismatch");
        Assert(snap.AntigravityRelatedPids.Contains(81234) && snap.AntigravityRelatedPids.Contains(81290) &&
               snap.AntigravityRelatedPids.Contains(81310) && snap.AntigravityRelatedPids.Contains(81350),
            "AntigravityRelatedPids must include Antigravity.exe, language_server.exe, and Antigravity-managed agy.exe");
        Assert(!snap.AntigravityRelatedPids.Contains(71472) && !snap.AntigravityRelatedPids.Contains(20252) &&
               !snap.AntigravityRelatedPids.Contains(47432) && !snap.AntigravityRelatedPids.Contains(55736) &&
               !snap.AntigravityRelatedPids.Contains(selfPid),
            "AntigravityRelatedPids must never include T3 Code, standalone agy.exe, or selfPid");

        // 4. ForceRestartAntigravityDesktopAsync: kills only Antigravity-related PIDs, waits for exit, relaunches Antigravity.exe once.
        var alive = new HashSet<int>(fullTree.Select(p => p.Pid));
        var killed = new List<int>();
        var launched = new List<string>();
        var runtime = new ProcessRuntimeService(
            logger: null,
            processEnumerator: () => fullTree.Where(p => alive.Contains(p.Pid)).ToList(),
            killProcess: pid => { killed.Add(pid); alive.Remove(pid); },
            isProcessAlive: pid => alive.Contains(pid),
            launchExecutable: path => launched.Add(path),
            delayAsync: (_, _) => Task.CompletedTask,
            selfPid: selfPid);

        var restart = await runtime.ForceRestartAntigravityDesktopAsync(snap);
        Assert(restart.KilledCount == 4, $"expected 4 killed Antigravity-related PIDs, got {restart.KilledCount}");
        Assert(killed.Contains(81234) && killed.Contains(81290) && killed.Contains(81310) && killed.Contains(81350),
            "all Antigravity Desktop processes, language_server, and its agy.exe must be killed");
        Assert(!killed.Contains(71472) && !killed.Contains(20252) && !killed.Contains(47432) &&
               !killed.Contains(55736) && !killed.Contains(selfPid),
            "T3 Code, standalone agy.exe, and selfPid must never be killed");
        Assert(launched.Count == 1 && launched[0] == desktopExe, $"expected Antigravity Desktop relaunched once at {desktopExe}");

        // 5. Missing executable path fails cleanly with antigravity_path_unavailable and kills nothing.
        var noPathKilled = 0;
        var noPathRuntime = new ProcessRuntimeService(
            logger: null,
            processEnumerator: () => [new RawProcessEntry(81234, 19496, "Antigravity.exe", null, t0)],
            killProcess: _ => noPathKilled++,
            isProcessAlive: _ => false,
            launchExecutable: _ => { },
            delayAsync: (_, _) => Task.CompletedTask,
            selfPid: selfPid);
        var threwUnavailable = false;
        try { await noPathRuntime.ForceRestartAntigravityDesktopAsync(); }
        catch (DomainException ex) when (ex.Code == "antigravity_path_unavailable") { threwUnavailable = true; }
        Assert(threwUnavailable && noPathKilled == 0,
            "missing Antigravity Desktop path must throw antigravity_path_unavailable without killing anything");

        // 6. Live read-only Windows Toolhelp32 enumeration sanity check (never kills anything).
        var liveRaw = ProcessRuntimeService.EnumerateWindowsProcesses();
        Assert(liveRaw.Count > 0 && liveRaw.Any(p => p.Pid == Environment.ProcessId),
            "live Windows process enumeration must include the current test process");
        var liveSnap = new ProcessRuntimeService().Inspect();
        Assert(liveSnap.AgyProcesses.All(p => p.Pid > 0) && !liveSnap.AntigravityRelatedPids.Contains(Environment.ProcessId),
            "live Inspect() must produce valid PIDs and never target self");
    }

    private static byte[] PbVarint(ulong value)
    {
        var list = new List<byte>(10);
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) b |= 0x80;
            list.Add(b);
        } while (value != 0);
        return [.. list];
    }

    private static byte[] PbFieldVarint(int fieldNumber, ulong value)
    {
        var tag = PbVarint(((ulong)fieldNumber << 3) | 0);
        var val = PbVarint(value);
        return [.. tag, .. val];
    }

    private static byte[] PbFieldBytes(int fieldNumber, byte[] payload)
    {
        var tag = PbVarint(((ulong)fieldNumber << 3) | 2);
        var len = PbVarint((ulong)payload.Length);
        return [.. tag, .. len, .. payload];
    }

    private static byte[] PbFieldString(int fieldNumber, string text) =>
        PbFieldBytes(fieldNumber, Encoding.UTF8.GetBytes(text));

    private static byte[] PbConcat(params byte[][] parts)
    {
        var total = parts.Sum(p => p.Length);
        var buf = new byte[total];
        var pos = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, buf, pos, p.Length);
            pos += p.Length;
        }
        return buf;
    }

    private static byte[] PbTimestamp(DateTimeOffset dto) =>
        PbFieldVarint(1, (ulong)dto.ToUnixTimeSeconds());

    private static byte[] PbUsage(
        int modelId, long uncached, long output, long cacheCreate, long cached,
        string? key11 = null, string? key12 = null)
    {
        var parts = new List<byte[]>();
        if (modelId > 0) parts.Add(PbFieldVarint(1, (ulong)modelId));
        if (uncached > 0) parts.Add(PbFieldVarint(2, (ulong)uncached));
        if (output > 0) parts.Add(PbFieldVarint(3, (ulong)output));
        if (cacheCreate > 0) parts.Add(PbFieldVarint(4, (ulong)cacheCreate));
        if (cached > 0) parts.Add(PbFieldVarint(5, (ulong)cached));
        if (!string.IsNullOrEmpty(key11)) parts.Add(PbFieldString(11, key11));
        if (!string.IsNullOrEmpty(key12)) parts.Add(PbFieldString(12, key12));
        return PbConcat([.. parts]);
    }

    private static byte[] PbGenMetaBlob(string modelName, int modelId, DateTimeOffset ts, byte[] usage)
    {
        var inner = PbConcat(
            modelId > 0 ? PbFieldVarint(3, (ulong)modelId) : [],
            PbFieldBytes(4, usage),
            PbFieldBytes(9, PbFieldBytes(4, PbTimestamp(ts))),
            !string.IsNullOrEmpty(modelName) ? PbFieldString(19, modelName) : []);
        return PbFieldBytes(1, inner);
    }

    private static byte[] PbStepMetaBlob(string modelName, int modelId, DateTimeOffset ts, byte[] usage)
    {
        var modelMsg = PbConcat(
            modelId > 0 ? PbFieldVarint(1, (ulong)modelId) : [],
            !string.IsNullOrEmpty(modelName) ? PbFieldString(12, modelName) : []);
        return PbConcat(
            PbFieldBytes(8, PbTimestamp(ts)),
            PbFieldBytes(9, usage),
            modelMsg.Length > 0 ? PbFieldBytes(24, modelMsg) : []);
    }

    private static void WriteSyntheticConversationDb(
        string dbPath,
        (long idx, byte[] data)[] genRows,
        (long idx, byte[] metadata)[] stepRows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        var rc = sqlite3_open_v2(Encoding.UTF8.GetBytes(dbPath + "\0"), out var db, 0x00000006, IntPtr.Zero);
        Assert(rc == 0 && db != IntPtr.Zero, $"failed to create conversation db: {dbPath}");
        try
        {
            ExecSqlite(db, "CREATE TABLE gen_metadata(idx INTEGER, data BLOB);");
            ExecSqlite(db, "CREATE TABLE steps(idx INTEGER, metadata BLOB);");
            foreach (var (idx, blob) in genRows)
                ExecSqlite(db, $"INSERT INTO gen_metadata(idx, data) VALUES({idx}, X'{Convert.ToHexString(blob)}');");
            foreach (var (idx, blob) in stepRows)
                ExecSqlite(db, $"INSERT INTO steps(idx, metadata) VALUES({idx}, X'{Convert.ToHexString(blob)}');");
        }
        finally
        {
            _ = sqlite3_close(db);
        }
    }

    private static async Task TestUsageStatsServiceAsync(string root)
    {
        var usageRoot = Path.Combine(root, "usage-stats-test");
        var storePaths = new AppPaths(Path.Combine(usageRoot, "store"), Path.Combine(usageRoot, "backups"));
        storePaths.EnsureDirectories();

        var t3UserData = Path.Combine(usageRoot, "t3-userdata");
        var providersDir = Path.Combine(t3UserData, "providers", "antigravity");
        var fixedNow = new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.FromHours(8));

        // Write synthetic LiteLLM pricing table in T3 cache (tests first-party alias + >200k context tier, 0 network)
        Directory.CreateDirectory(t3UserData);
        File.WriteAllText(Path.Combine(t3UserData, "usage-model-rates.json"), JsonSerializer.Serialize(new
        {
            fetchedAtMs = fixedNow.ToUnixTimeMilliseconds(),
            document = new Dictionary<string, object>
            {
                ["gemini/gemini-4-neon"] = new Dictionary<string, object>
                {
                    ["input_cost_per_token"] = 2.0e-6,
                    ["output_cost_per_token"] = 10.0e-6,
                    ["cache_read_input_token_cost"] = 0.2e-6,
                    ["input_cost_per_token_above_200k_tokens"] = 4.0e-6,
                    ["output_cost_per_token_above_200k_tokens"] = 20.0e-6,
                    ["cache_read_input_token_cost_above_200k_tokens"] = 0.4e-6,
                },
                ["claude-opus-4-6"] = new Dictionary<string, object>
                {
                    ["input_cost_per_token"] = 5.0e-6,
                    ["output_cost_per_token"] = 25.0e-6,
                    ["cache_read_input_token_cost"] = 0.5e-6,
                    ["cache_creation_input_token_cost"] = 6.25e-6,
                },
                ["gemini-3.5-flash"] = new Dictionary<string, object>
                {
                    ["input_cost_per_token"] = 0.3e-6,
                    ["output_cost_per_token"] = 2.5e-6,
                    ["cache_read_input_token_cost"] = 0.03e-6,
                },
            },
        }), Encoding.UTF8);

        // Instance A1 -> EmailA (2 records, one duplicated across gen_metadata + steps to test Union-Find dedupe)
        var instA1 = Path.Combine(providersDir, "aaa111111111", "antigravity-acp");
        Directory.CreateDirectory(instA1);
        File.WriteAllText(Path.Combine(instA1, "antigravity-oauth-token"),
            JsonSerializer.Serialize(new { id_token_email = EmailA }));
        var tsNov30 = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.FromHours(8));
        var tsDec01 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(8));
        var usageNeonTier = PbUsage(0, uncached: 50_000, output: 10_000, cacheCreate: 0, cached: 200_000, key11: "dup-key-1");
        var usageOpusToday = PbUsage(1026, uncached: 10_000, output: 2_000, cacheCreate: 5_000, cached: 40_000, key12: "opus-key-2");
        WriteSyntheticConversationDb(
            Path.Combine(instA1, "conversations", "sess-a1.db"),
            genRows: [(1, PbGenMetaBlob("gemini-4-neon", 0, tsNov30, usageNeonTier))],
            stepRows:
            [
                (1, PbStepMetaBlob("gemini-4-neon", 0, tsNov30, usageNeonTier)), // duplicate of gen row 1 -> must dedupe!
                (2, PbStepMetaBlob("", 1026, tsDec01, usageOpusToday)),          // modelId 1026 -> claude-opus-4-6 fallback
            ]);

        // Instance A2 -> same EmailA in uppercase (must merge with instA1 under first@example.test)
        var instA2 = Path.Combine(providersDir, "aaa222222222", "antigravity-acp");
        Directory.CreateDirectory(instA2);
        File.WriteAllText(Path.Combine(instA2, "antigravity-oauth-token"),
            JsonSerializer.Serialize(new { id_token_email = EmailA.ToUpperInvariant() }));
        var tsNov29 = new DateTimeOffset(2026, 11, 29, 14, 0, 0, TimeSpan.FromHours(8));
        var usageNeonBase = PbUsage(0, uncached: 20_000, output: 5_000, cacheCreate: 0, cached: 80_000, key11: "neon-base-3");
        WriteSyntheticConversationDb(
            Path.Combine(instA2, "conversations", "sess-a2.db"),
            genRows: [(1, PbGenMetaBlob("gemini-4-neon", 0, tsNov29, usageNeonBase))],
            stepRows: []);

        // Instance B -> EmailB (gemini-3-flash-agent -> maps to gemini-3.5-flash)
        var instB = Path.Combine(providersDir, "bbb333333333", "antigravity-acp");
        Directory.CreateDirectory(instB);
        File.WriteAllText(Path.Combine(instB, "antigravity-oauth-token"),
            JsonSerializer.Serialize(new { id_token_email = EmailB }));
        var tsNov28 = new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.FromHours(8));
        var usageFlash = PbUsage(0, uncached: 100_000, output: 20_000, cacheCreate: 0, cached: 0, key11: "flash-key-4");
        WriteSyntheticConversationDb(
            Path.Combine(instB, "conversations", "sess-b1.db"),
            genRows: [],
            stepRows: [(1, PbStepMetaBlob("gemini-3-flash-agent", 0, tsNov28, usageFlash))]);

        // Sibling .gemini/antigravity-cli directory must NEVER be scanned!
        var geminiCliDb = Path.Combine(usageRoot, ".gemini", "antigravity-cli", "conversations", "ignored.db");
        WriteSyntheticConversationDb(
            geminiCliDb,
            genRows: [(1, PbGenMetaBlob("gemini-4-neon", 0, tsDec01, PbUsage(0, 999_999, 999_999, 0, 0, key11: "should-ignore")))],
            stepRows: []);

        using var logger = new SafeLogger(storePaths.LogsDirectory);
        var service = new UsageStatsService(storePaths, logger, t3UserDataDir: t3UserData, httpClient: null, nowProvider: () => fixedNow);

        // 1. Last7Days report (all accounts)
        var r7 = await service.ComputeReportAsync(UsageTimeRange.Last7Days);
        Assert(r7.ScannedInstances == 3 && r7.ScannedDatabases == 3,
            $"expected 3 scanned instances/dbs, got {r7.ScannedInstances}/{r7.ScannedDatabases}");
        Assert(r7.Sessions == 3 && r7.Records == 4 && r7.UnpricedRecords == 0,
            $"expected 3 sessions / 4 deduped records / 0 unpriced, got {r7.Sessions}/{r7.Records}/{r7.UnpricedRecords}");
        Assert(r7.ByAccount.Count == 2,
            $"expected 2 merged accounts (EmailA merged across 2 instances + EmailB), got {r7.ByAccount.Count}");
        Assert(r7.DailySeries.Count == 7, $"expected 7 continuous daily points, got {r7.DailySeries.Count}");

        // Verify exact pricing math:
        // Rec1 (sess-a1, >200k tier neon): 50k*4e-6 (0.20) + 200k*0.4e-6 (0.08) + 10k*20e-6 (0.20) = $0.48; savings = 200k*(4-0.4)e-6 = $0.72
        // Rec2 (sess-a1, opus): 10k*5e-6 (0.05) + 40k*0.5e-6 (0.02) + 5k*6.25e-6 (0.03125) + 2k*25e-6 (0.05) = $0.15125; savings = 40k*(5-0.5)e-6 = $0.18
        // Rec3 (sess-a2, base tier neon): 20k*2e-6 (0.04) + 80k*0.2e-6 (0.016) + 5k*10e-6 (0.05) = $0.106; savings = 80k*(2-0.2)e-6 = $0.144
        // Rec4 (sess-b1, flash): 100k*0.3e-6 (0.03) + 20k*2.5e-6 (0.05) = $0.08; savings = $0
        // Total = $0.81725, Savings = $1.044
        const double expectedTotal = 0.48 + 0.15125 + 0.106 + 0.08;
        const double expectedSavings = 0.72 + 0.18 + 0.144;
        Assert(Math.Abs(r7.TotalCostUsd - expectedTotal) < 1e-6,
            $"expected TotalCostUsd={expectedTotal:F6}, got {r7.TotalCostUsd:F6}");
        Assert(Math.Abs(r7.CacheSavingsUsd - expectedSavings) < 1e-6,
            $"expected CacheSavingsUsd={expectedSavings:F6}, got {r7.CacheSavingsUsd:F6}");
        Assert(r7.Totals.UncachedInputTokens == 180_000 && r7.Totals.CachedInputTokens == 320_000 &&
               r7.Totals.CacheCreationTokens == 5_000 && r7.Totals.OutputTokens == 37_000,
            $"token totals mismatch: {r7.Totals}");

        var acctA = r7.ByAccount.FirstOrDefault(a => a.AccountKey.Equals(EmailA, StringComparison.OrdinalIgnoreCase));
        Assert(acctA is not null && acctA.Sessions == 2 && Math.Abs(acctA.CostUsd - (0.48 + 0.15125 + 0.106)) < 1e-6,
            $"EmailA merged account summary mismatch: {acctA}");

        // 2. Single-account filter (EmailA only)
        var rSingle = await service.ComputeReportAsync(UsageTimeRange.Last7Days, filterEmail: EmailA);
        Assert(rSingle.Sessions == 2 && rSingle.Records == 3 && rSingle.ByAccount.Count == 1,
            $"single-account filter mismatch: sessions={rSingle.Sessions}, records={rSingle.Records}");
        Assert(Math.Abs(rSingle.TotalCostUsd - (0.48 + 0.15125 + 0.106)) < 1e-6,
            $"single-account cost mismatch: {rSingle.TotalCostUsd:F6}");

        // 3. Today range (only Dec 01 opus record)
        var rToday = await service.ComputeReportAsync(UsageTimeRange.Today);
        Assert(rToday.Sessions == 1 && rToday.Records == 1 && Math.Abs(rToday.TotalCostUsd - 0.15125) < 1e-6,
            $"Today filter mismatch: sessions={rToday.Sessions}, records={rToday.Records}, cost={rToday.TotalCostUsd:F6}");
    }

    private static async Task TestQuotaValueEstimationAsync(string root)
    {
        var estRoot = Path.Combine(root, "quota-value-test");
        var paths = new AppPaths(Path.Combine(estRoot, "store"), Path.Combine(estRoot, "backups"));
        paths.EnsureDirectories();
        var t3UserData = Path.Combine(estRoot, "t3-userdata");
        var providersDir = Path.Combine(t3UserData, "providers", "antigravity");
        var fixedNow = new DateTimeOffset(2026, 12, 1, 15, 30, 0, TimeSpan.FromHours(8));

        Directory.CreateDirectory(t3UserData);
        File.WriteAllText(Path.Combine(t3UserData, "usage-model-rates.json"), JsonSerializer.Serialize(new
        {
            fetchedAtMs = fixedNow.ToUnixTimeMilliseconds(),
            document = new Dictionary<string, object>
            {
                ["gemini-4-neon"] = new Dictionary<string, object>
                {
                    ["input_cost_per_token"] = 2.0e-6,
                    ["output_cost_per_token"] = 10.0e-6,
                    ["cache_read_input_token_cost"] = 0.2e-6,
                },
                ["claude-opus-4-6"] = new Dictionary<string, object>
                {
                    ["input_cost_per_token"] = 5.0e-6,
                    ["output_cost_per_token"] = 25.0e-6,
                    ["cache_read_input_token_cost"] = 0.5e-6,
                },
            },
        }), Encoding.UTF8);

        // EmailA spent $4.00 on gemini-4-neon (2M uncached * 2e-6 = $4.00) and $2.50 on claude-opus-4-6 (500k uncached * 5e-6 = $2.50) within current windows.
        var instA = Path.Combine(providersDir, "qv111111", "antigravity-acp");
        Directory.CreateDirectory(instA);
        File.WriteAllText(Path.Combine(instA, "antigravity-oauth-token"),
            JsonSerializer.Serialize(new { id_token_email = EmailA }));
        var tsRecent = fixedNow.AddMinutes(-30);
        WriteSyntheticConversationDb(
            Path.Combine(instA, "conversations", "qv-a.db"),
            genRows:
            [
                (1, PbGenMetaBlob("gemini-4-neon", 0, tsRecent, PbUsage(0, uncached: 2_000_000, output: 0, cacheCreate: 0, cached: 0, key11: "qv-g1"))),
                (2, PbGenMetaBlob("claude-opus-4-6", 0, tsRecent, PbUsage(0, uncached: 500_000, output: 0, cacheCreate: 0, cached: 0, key11: "qv-c1"))),
            ],
            stepRows: []);

        var store = new StateStore(paths);
        // EmailA (Pro): gemini-5h=84% (used 16% -> implied full $25.00), gemini-weekly=96% (used 4% -> implied full $100.00), 3p-weekly=50% (used 50% -> implied full $5.00), 3p-5h=100% (capped by 3p-weekly avail $2.50!)
        store.RecordDefaultObservation(new QueryObservation
        {
            Email = EmailA,
            QuotaReady = true,
            Snapshot = new QuotaSnapshot
            {
                CapturedAt = fixedNow.ToUniversalTime().ToString("O"),
                PlanTier = "Google AI Pro",
                Quota = new()
                {
                    ["gemini-5h"] = new() { RemainingFraction = 0.84, ResetTime = fixedNow.AddHours(4).ToUniversalTime().ToString("O") },
                    ["gemini-weekly"] = new() { RemainingFraction = 0.96, ResetTime = fixedNow.AddDays(6).ToUniversalTime().ToString("O") },
                    ["3p-weekly"] = new() { RemainingFraction = 0.50, ResetTime = fixedNow.AddDays(3).ToUniversalTime().ToString("O") },
                    ["3p-5h"] = new() { RemainingFraction = 1.00, ResetTime = "1970-01-01T00:00:00Z" },
                },
            },
        });
        // EmailB (Pro, 100% full -> inherits same-tier peer calibration from EmailA!)
        store.RecordDefaultObservation(new QueryObservation
        {
            Email = EmailB,
            QuotaReady = true,
            Snapshot = new QuotaSnapshot
            {
                CapturedAt = fixedNow.ToUniversalTime().ToString("O"),
                PlanTier = "Google AI Pro",
                Quota = new()
                {
                    ["gemini-5h"] = new() { RemainingFraction = 1.0, ResetTime = fixedNow.AddHours(5).ToUniversalTime().ToString("O") },
                    ["gemini-weekly"] = new() { RemainingFraction = 1.0, ResetTime = fixedNow.AddDays(7).ToUniversalTime().ToString("O") },
                    ["3p-weekly"] = new() { RemainingFraction = 1.0, ResetTime = "1970-01-01T00:00:00Z" },
                    ["3p-5h"] = new() { RemainingFraction = 1.0, ResetTime = "1970-01-01T00:00:00Z" },
                },
            },
        });
        // EmailC (Ultra, no peers -> falls back to Ultra tier prior: gemini 125/525 + 3p 25/25 = 150/550)
        store.RecordDefaultObservation(new QueryObservation
        {
            Email = EmailC,
            QuotaReady = true,
            Snapshot = new QuotaSnapshot
            {
                CapturedAt = fixedNow.ToUniversalTime().ToString("O"),
                PlanTier = "Google AI Ultra",
                Quota = new()
                {
                    ["gemini-5h"] = new() { RemainingFraction = 1.0, ResetTime = fixedNow.AddHours(5).ToUniversalTime().ToString("O") },
                    ["gemini-weekly"] = new() { RemainingFraction = 0.5, ResetTime = fixedNow.AddDays(4).ToUniversalTime().ToString("O") },
                },
            },
        });

        using var logger = new SafeLogger(paths.LogsDirectory);
        var svc = new UsageStatsService(paths, logger, t3UserDataDir: t3UserData, httpClient: null, nowProvider: () => fixedNow);
        var res = await svc.RecalculateQuotaValuesAsync(store);

        Assert(res.ContainsKey(EmailA) && res.ContainsKey(EmailB) && res.ContainsKey(EmailC), "all 3 accounts should have quota value estimates");

        // EmailA: gemini avail5h=25*0.84=21.0, avail1w=100*0.96=96.0; 3p avail1w=5*0.5=2.5, avail5h=min(5*1.0, 2.5)=2.5 -> total 23.5/5h, 98.5/1w
        var estA = res[EmailA];
        Assert(estA.Source == "self", $"EmailA expected source=self, got {estA.Source}");
        Assert(Math.Abs(estA.Available5hUsd - 23.5) < 0.05 && Math.Abs(estA.AvailableWeeklyUsd - 98.5) < 0.05,
            $"EmailA expected 23.5/5h 98.5/1w, got {estA.Available5hUsd}/{estA.AvailableWeeklyUsd}");

        // EmailB (100% Pro): inherits EmailA's calibrated Pro capacities (25+5=30/5h, 100+5=105/1w)
        var estB = res[EmailB];
        Assert(estB.Source == "tier_peer", $"EmailB expected source=tier_peer, got {estB.Source}");
        Assert(Math.Abs(estB.Available5hUsd - 30.0) < 0.05 && Math.Abs(estB.AvailableWeeklyUsd - 105.0) < 0.05,
            $"EmailB expected 30.0/5h 105.0/1w, got {estB.Available5hUsd}/{estB.AvailableWeeklyUsd}");

        // EmailC (Ultra, gemini-only buckets): full 125/525, rem 1.0 / 0.5 -> avail 125.0/5h, 262.5/1w
        var estC = res[EmailC];
        Assert(estC.Source == "tier_prior", $"EmailC expected source=tier_prior, got {estC.Source}");
        Assert(Math.Abs(estC.Available5hUsd - 125.0) < 0.05 && Math.Abs(estC.AvailableWeeklyUsd - 262.5) < 0.05,
            $"EmailC expected 125.0/5h 262.5/1w, got {estC.Available5hUsd}/{estC.AvailableWeeklyUsd}");

        // Verify persistence after EmailA resets back to 100% (remembers its own calibrated 30.0/5h 105.0/1w!)
        var laterNow = fixedNow.AddHours(6);
        store.RecordDefaultObservation(new QueryObservation
        {
            Email = EmailA,
            QuotaReady = true,
            Snapshot = new QuotaSnapshot
            {
                CapturedAt = laterNow.ToUniversalTime().ToString("O"),
                PlanTier = "Google AI Pro",
                Quota = new()
                {
                    ["gemini-5h"] = new() { RemainingFraction = 1.0, ResetTime = laterNow.AddHours(5).ToUniversalTime().ToString("O") },
                    ["gemini-weekly"] = new() { RemainingFraction = 1.0, ResetTime = laterNow.AddDays(7).ToUniversalTime().ToString("O") },
                    ["3p-weekly"] = new() { RemainingFraction = 1.0, ResetTime = "1970-01-01T00:00:00Z" },
                    ["3p-5h"] = new() { RemainingFraction = 1.0, ResetTime = "1970-01-01T00:00:00Z" },
                },
            },
        });
        var svcLater = new UsageStatsService(paths, logger, t3UserDataDir: t3UserData, httpClient: null, nowProvider: () => laterNow);
        var resLater = await svcLater.RecalculateQuotaValuesAsync(store);
        Assert(resLater[EmailA].Source == "self" &&
               Math.Abs(resLater[EmailA].Available5hUsd - 30.0) < 0.05 &&
               Math.Abs(resLater[EmailA].AvailableWeeklyUsd - 105.0) < 0.05,
            $"EmailA after reset should retain persisted self-calibration (30/105), got {resLater[EmailA].Available5hUsd}/{resLater[EmailA].AvailableWeeklyUsd}");
    }

    private static async Task TestAccountNotesAsync(string root)
    {
        // Sanitization: trim, collapse newlines/tabs/spaces, strip control chars, cap at MaxNoteLength
        Assert(Validation.SanitizeNote("  主力\r\n  开发\t账号  ") == "主力 开发 账号", "SanitizeNote collapses whitespace");
        Assert(Validation.SanitizeNote("   \r\n\t ") == "", "SanitizeNote clears whitespace-only");
        Assert(Validation.SanitizeNote("abc\0def") == "abcdef", "SanitizeNote strips control chars");
        var overlong = new string('x', 90);
        Assert(Validation.SanitizeNote(overlong).Length == Validation.MaxNoteLength, "SanitizeNote caps at MaxNoteLength");

        var dir = Path.Combine(root, "notes-src");
        var paths = new AppPaths(dir, Path.Combine(root, "notes-src-bak"));
        using var logger = new SafeLogger(paths.LogsDirectory);
        var store = new StateStore(paths);
        var slot = new FakeSlot(Sample(EmailA).Windows);
        var cli = new FakeCli(slot);
        var profiles = new ProfileService(store, cli, slot, logger);
        var transfer = new TransferService(store, profiles);

        store.AddAccount(EmailA, "主账号");
        store.AddAccount(EmailB, "备用");

        var savedA = store.SetAccountNote(EmailA, "  高频主力\n写代码用  ");
        Assert(savedA == "高频主力 写代码用", $"Unexpected saved note: {savedA}");
        Assert(store.ListAccounts().First(a => a.Email == EmailA).Note == "高频主力 写代码用", "Note persisted in StateStore");

        // Undo removal preserves note
        var removed = store.RemoveAccount(EmailA);
        Assert(removed.Note == "高频主力 写代码用", "Removed entry retains note");
        store.RestoreRemoved(removed);
        Assert(store.ListAccounts().First(a => a.Email == EmailA).Note == "高频主力 写代码用", "RestoreRemoved preserves note");

        // Export/Import zip preserves note and fills empty note on existing account without overwriting non-empty local note
        var zipPath = Path.Combine(root, "notes-bundle.zip");
        transfer.ExportAccountsZip(zipPath, replace: true);

        var dstDir = Path.Combine(root, "notes-dst");
        var dstPaths = new AppPaths(dstDir, Path.Combine(root, "notes-dst-bak"));
        using var dstLogger = new SafeLogger(dstPaths.LogsDirectory);
        var dstStore = new StateStore(dstPaths);
        var dstProfiles = new ProfileService(dstStore, cli, new FakeSlot(null), dstLogger);
        var dstTransfer = new TransferService(dstStore, dstProfiles);
        dstStore.AddAccount(EmailB, "备用");
        dstStore.SetAccountNote(EmailB, "本地已有备注");

        dstTransfer.ImportAccountsZip(zipPath);
        Assert(dstStore.ListAccounts().First(a => a.Email == EmailA).Note == "高频主力 写代码用", "Zip import restores note for new account");
        Assert(dstStore.ListAccounts().First(a => a.Email == EmailB).Note == "本地已有备注", "Zip import preserves non-empty local note");

        // CLI accounts JSON includes note field
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliRunner.RunAsync(["--state-dir", dir, "accounts"], stdout, stderr);
        Assert(code == 0, $"CLI accounts failed: {stderr}");
        var json = JsonNode.Parse(stdout.ToString())?.AsObject();
        var accA = json?["accounts"]?.AsArray().FirstOrDefault(n => n?["email"]?.GetValue<string>() == EmailA);
        Assert(accA?["note"]?.GetValue<string>() == "高频主力 写代码用", $"CLI accounts note mismatch: {stdout}");

        // Clear note
        var cleared = store.SetAccountNote(EmailA, "   ");
        Assert(cleared == "" && store.ListAccounts().First(a => a.Email == EmailA).Note == "", "Clearing note persists empty string");
    }

    private static async Task TestUnifiedCredentialSlotAndSwitchAsync(string root)
    {
        var dir = Path.Combine(root, "unified-slot");
        var paths = new AppPaths(dir, Path.Combine(root, "unified-slot-bak"));
        using var logger = new SafeLogger(paths.LogsDirectory);
        var store = new StateStore(paths);
        var flagPath = Path.Combine(dir, "gemini-home", AppConstants.UnifiedSessionFlagFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(flagPath)!);

        var credAUnified = new WindowsCredentialData
        {
            Data = JsonSerializer.Serialize(new
            {
                token = new { access_token = "ya29.u-a", refresh_token = "1//rt-unified-a", token_type = "Bearer" },
                auth_method = "consumer",
                unified = true,
                id_token_email = EmailA,
                writer_id = "writer-test-a",
                fixture_email = EmailA,
            }),
            User = AppConstants.UnifiedCredentialUser,
            Persist = 2,
        };
        var credBLegacy = new WindowsCredentialData
        {
            Data = JsonSerializer.Serialize(new
            {
                token = new { access_token = "ya29.l-b", refresh_token = "1//rt-legacy-b", token_type = "Bearer" },
                auth_method = "consumer",
                id_token_email = EmailB,
                fixture_email = EmailB,
            }),
            User = "antigravity",
            Persist = 2,
        };

        // Repro agy 1.6.4 unified state: only gemini:antigravity-unified exists + antigravity-unified-session marker; gemini:antigravity is absent.
        var backend = new InMemoryCredentialBackend();
        backend.Write(AppConstants.UnifiedCredentialTarget, credAUnified);
        File.WriteAllBytes(flagPath, []);

        var slot = new WindowsCredentialSlot(
            AppConstants.CredentialTarget,
            AppConstants.UnifiedCredentialTarget,
            flagPath,
            backend);
        Assert(slot.Get()?.Equals(credAUnified) == true, "Dual-slot Get must read gemini:antigravity-unified when legacy target is absent");

        // Fallback when marker is missing but unified target exists
        File.Delete(flagPath);
        Assert(slot.Get()?.Equals(credAUnified) == true, "Dual-slot Get must fall back to unified target when legacy is absent");
        File.WriteAllBytes(flagPath, []);

        var cli = new FakeCli(slot);
        var profiles = new ProfileService(store, cli, slot, logger);
        profiles.SaveProfile(new LoginProfilePayload { Email = EmailA, Windows = credAUnified });
        profiles.SaveProfile(new LoginProfilePayload { Email = EmailB, Windows = credBLegacy });

        // 1. Switch Unified (EmailA) -> Legacy (EmailB)
        var obsB = await profiles.SwitchAsync(EmailB, EmailA);
        Assert(obsB.Email == EmailB, "Unified->Legacy switch must succeed");
        Assert(backend.Read(AppConstants.CredentialTarget)?.Equals(credBLegacy) == true, "Legacy target must be written");
        Assert(backend.Read(AppConstants.UnifiedCredentialTarget) is null, "Unified target must be cleared after switching to legacy");
        Assert(!File.Exists(flagPath), "Unified session marker must be removed after switching to legacy");

        // 2. Switch Legacy (EmailB) -> Unified (EmailA)
        var obsA = await profiles.SwitchAsync(EmailA, EmailB);
        Assert(obsA.Email == EmailA, "Legacy->Unified switch must succeed");
        Assert(backend.Read(AppConstants.UnifiedCredentialTarget)?.Equals(credAUnified) == true, "Unified target must be written");
        Assert(backend.Read(AppConstants.CredentialTarget) is null, "Legacy target must be cleared after switching to unified");
        Assert(File.Exists(flagPath), "Unified session marker must be recreated after switching to unified");

        // 3. Rollback on verification failure: Unified (EmailA) -> Legacy (EmailB) fails -> restores unified slot + flag
        cli.ForceWrongEmail = EmailC;
        var reverted = false;
        try { await profiles.SwitchAsync(EmailB, EmailA); }
        catch (DomainException ex) when (ex.Code == "switch_reverted") { reverted = true; }
        cli.ForceWrongEmail = null;
        Assert(reverted, "Wrong target identity must revert to unified source");
        Assert(backend.Read(AppConstants.UnifiedCredentialTarget)?.Equals(credAUnified) == true, "Rollback must restore unified target");
        Assert(backend.Read(AppConstants.CredentialTarget) is null, "Rollback must clear failed legacy target");
        Assert(File.Exists(flagPath), "Rollback must restore unified session marker");

        // 4. ClearIfUnchanged clears unified target and removes unified session marker
        Assert(slot.ClearIfUnchanged(credAUnified), "ClearIfUnchanged must clear matching unified credential");
        Assert(backend.Read(AppConstants.UnifiedCredentialTarget) is null && !File.Exists(flagPath),
            "ClearIfUnchanged must remove both unified credential and session flag");
    }

    private static Task TestLoginStatusParserAsync()
    {
        Assert(AgyCliService.ParseLoginStatusEmail("Signed in as person@example.test (Google OAuth).\n") == "person@example.test",
            "Should parse standard login --status output");
        Assert(AgyCliService.ParseLoginStatusEmail("Signed in as: Studio@Example.Test.\r\n") == "studio@example.test",
            "Should parse colon variant and normalize email");
        Assert(AgyCliService.ParseLoginStatusEmail("\x1b[32mSigned in as first@example.test (Google OAuth).\x1b[0m") == "first@example.test",
            "Should strip ANSI escapes");
        Assert(AgyCliService.ParseLoginStatusEmail("Error: not signed in") is null,
            "Should reject non-matching output");
        return Task.CompletedTask;
    }

    private static async Task TestAccountOrderPersistenceAsync(string root)
    {
        // Pure order calculation checks
        var baseOrder = new[] { EmailA, EmailB, EmailC };
        var movedForward = StateStore.ComputeMovedOrder(baseOrder, EmailA, EmailC);
        Assert(movedForward.SequenceEqual([EmailB, EmailC, EmailA]), $"Expected [B,C,A], got [{string.Join(',', movedForward)}]");
        var movedBackward = StateStore.ComputeMovedOrder(baseOrder, EmailC, EmailA);
        Assert(movedBackward.SequenceEqual([EmailC, EmailA, EmailB]), $"Expected [C,A,B], got [{string.Join(',', movedBackward)}]");
        var noopSame = StateStore.ComputeMovedOrder(baseOrder, EmailB, EmailB);
        Assert(noopSame.SequenceEqual(baseOrder), "Same source and target must be no-op");
        var noopUnknown = StateStore.ComputeMovedOrder(baseOrder, "missing@example.test", EmailA);
        Assert(noopUnknown.SequenceEqual(baseOrder), "Unknown email must be no-op");

        // Filtered visible-subset reorder merge keeps hidden accounts at their original slots
        const string emailD0 = "fourth@example.test";
        var mergedSubset = StateStore.MergeVisibleOrder([EmailA, EmailB, EmailC, emailD0], [emailD0, EmailB]);
        Assert(mergedSubset.SequenceEqual([EmailA, emailD0, EmailC, EmailB]),
            $"MergeVisibleOrder mismatch: [{string.Join(',', mergedSubset)}]");
        var mergedUnfiltered = StateStore.MergeVisibleOrder([EmailA, EmailB, EmailC], [EmailC, EmailA, EmailB]);
        Assert(mergedUnfiltered.SequenceEqual([EmailC, EmailA, EmailB]),
            "MergeVisibleOrder full list mismatch");

        // Persistence & backward compatibility
        var dir = Path.Combine(root, "order-src");
        var paths = new AppPaths(dir, Path.Combine(root, "order-bak"));
        var store = new StateStore(paths);
        store.AddAccount(EmailA, "A");
        await Task.Delay(5);
        store.AddAccount(EmailB, "B");
        await Task.Delay(5);
        store.AddAccount(EmailC, "C");
        Assert(store.ListAccounts().Select(a => a.Email).SequenceEqual([EmailA, EmailB, EmailC]), "Initial FirstSeen order");

        // Reorder with switchToFixedOrder when current_first is enabled
        store.Mutate(doc => doc.Preferences.OrderMode = "current_first");
        var reordered = store.ReorderAccounts([EmailC, EmailA, EmailB], switchToFixedOrder: true);
        Assert(reordered.SequenceEqual([EmailC, EmailA, EmailB]), "ReorderAccounts return order mismatch");
        Assert(store.ListAccounts().Select(a => a.Email).SequenceEqual([EmailC, EmailA, EmailB]), "Persisted ListAccounts order mismatch");
        Assert(store.ReadSnapshot().Preferences.OrderMode == "fixed", "Manual reorder must switch current_first to fixed");

        // MoveAccount persists updated SortOrder
        var (moved, switched) = store.MoveAccount(EmailB, EmailC, switchToFixedOrder: true);
        Assert(!switched && moved.SequenceEqual([EmailB, EmailC, EmailA]), "MoveAccount order mismatch");
        Assert(store.ListAccounts().Select(a => a.Email).SequenceEqual([EmailB, EmailC, EmailA]), "ListAccounts after MoveAccount mismatch");

        // Newly added account without SortOrder appends after ordered accounts
        const string emailD = "fourth@example.test";
        store.AddAccount(emailD, "D");
        Assert(store.ListAccounts().Select(a => a.Email).SequenceEqual([EmailB, EmailC, EmailA, emailD]),
            "New unordered account must append after explicitly ordered accounts");

        // Undo removal preserves SortOrder position
        var removedC = store.RemoveAccount(EmailC);
        Assert(removedC.SortOrder == 1, $"Removed account should keep SortOrder=1, got {removedC.SortOrder}");
        store.RestoreRemoved(removedC);
        Assert(store.ListAccounts().Select(a => a.Email).SequenceEqual([EmailB, EmailC, EmailA, emailD]),
            "RestoreRemoved must restore original custom SortOrder position");

        // CLI accounts JSON exposes sort_order in custom order
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliRunner.RunAsync(["--state-dir", dir, "accounts"], stdout, stderr);
        Assert(code == 0, $"CLI accounts failed: {stderr}");
        var arr = JsonNode.Parse(stdout.ToString())?["accounts"]?.AsArray();
        Assert(arr is not null && arr.Count == 4, "Expected 4 accounts in CLI output");
        Assert(arr![0]?["email"]?.GetValue<string>() == EmailB && arr[0]?["sort_order"]?.GetValue<int>() == 0,
            $"CLI accounts custom order/sort_order mismatch: {stdout}");
        Assert(arr[3]?["email"]?.GetValue<string>() == emailD && arr[3]?["sort_order"] is null,
            $"CLI accounts unordered trailing account mismatch: {stdout}");
    }

    private static Task TestSkipStarterAutoRefreshAsync(string root)
    {
        Assert(QuotaCachePolicy.IsAntigravityStarterTier("Antigravity Starter Quota"), "Full Starter tier string should match");
        Assert(QuotaCachePolicy.IsAntigravityStarterTier("Antigravity Star"), "Abbreviated Star tier string should match");
        Assert(QuotaCachePolicy.IsAntigravityStarterTier("  antigravity starter quota  "), "Case-insensitive Starter match");
        Assert(!QuotaCachePolicy.IsAntigravityStarterTier("Google AI Pro"), "Pro must not match Starter");
        Assert(!QuotaCachePolicy.IsAntigravityStarterTier("Google AI Ultra"), "Ultra must not match Starter");
        Assert(!QuotaCachePolicy.IsAntigravityStarterTier("Free"), "Free must not match Starter");
        Assert(!QuotaCachePolicy.IsAntigravityStarterTier(null), "Null must not match Starter");

        Assert(!QuotaCachePolicy.ShouldSkipAutoRefreshForTier("Antigravity Starter Quota", skipStarterAutoRefresh: false),
            "Disabled setting must not skip Starter");
        Assert(QuotaCachePolicy.ShouldSkipAutoRefreshForTier("Antigravity Starter Quota", skipStarterAutoRefresh: true),
            "Enabled setting must skip Starter");
        Assert(!QuotaCachePolicy.ShouldSkipAutoRefreshForTier("Google AI Pro", skipStarterAutoRefresh: true),
            "Enabled setting must never skip Pro");

        var dir = Path.Combine(root, "starter-pref");
        var paths = new AppPaths(dir, Path.Combine(root, "starter-pref-bak"));
        var store = new StateStore(paths);
        Assert(!store.ReadSnapshot().Preferences.SkipStarterAutoRefresh, "SkipStarterAutoRefresh must default to false");
        store.Mutate(doc => doc.Preferences.SkipStarterAutoRefresh = true);
        Assert(store.ReadSnapshot().Preferences.SkipStarterAutoRefresh, "SkipStarterAutoRefresh must persist in state.json");
        return Task.CompletedTask;
    }

    private sealed class InMemoryCredentialBackend : IWindowsCredentialBackend
    {
        private readonly Dictionary<string, WindowsCredentialData> _store = new(StringComparer.Ordinal);
        public WindowsCredentialData? Read(string target) => _store.TryGetValue(target, out var v) ? v : null;
        public void Write(string target, WindowsCredentialData item) => _store[target] = item;
        public bool Delete(string target)
        {
            _store.Remove(target);
            return true;
        }
    }

    private sealed class FakeSlot : ICredentialSlot
    {
        private WindowsCredentialData? _val;
        public FakeSlot(WindowsCredentialData? initial) => _val = initial;
        public WindowsCredentialData? Get() => _val;
        public void Put(WindowsCredentialData item) => _val = item;
        public bool ClearIfUnchanged(WindowsCredentialData expected)
        {
            if (_val is null || !_val.Equals(expected)) return false;
            _val = null;
            return true;
        }
    }

    private sealed class FakeCli : IAgyCliService
    {
        private readonly ICredentialSlot _slot;
        public string? ForceWrongEmail { get; set; }
        public string? ForceProfileErrorCode { get; set; }
        public int? FailAfterCalls { get; set; }
        public Action? OnQueryDefault { get; set; }
        private int _calls;
        private int _profileCalls;
        public int Calls => _calls;
        public int ProfileCalls => _profileCalls;
        public void ResetCalls() { _calls = 0; _profileCalls = 0; }

        public FakeCli(ICredentialSlot slot) => _slot = slot;
        public string LocateAgy(string? selectedPath = null) => @"C:\agy.exe";
        public Task<CliProbeResult> ProbeAsync(string? selectedPath = null, CancellationToken ct = default) =>
            Task.FromResult(new CliProbeResult(@"C:\agy.exe", "1.5.15"));
        public bool IsVersionVerified(CliProbeResult probe, StateStore? store = null) => true;
        public Task<CliProbeResult> VerifyVersionCompatibilityAsync(string? selectedPath, StateStore store, CancellationToken ct = default) =>
            ProbeAsync(selectedPath, ct);

        public Task<QueryObservation> QueryDefaultAsync(string? selectedPath = null, StateStore? store = null, CancellationToken ct = default)
        {
            _calls++;
            OnQueryDefault?.Invoke();
            if (FailAfterCalls.HasValue && _calls > FailAfterCalls.Value)
                throw new DomainException("usage_timeout", "Simulated failure");
            var cur = _slot.Get() ?? throw new DomainException("agy_sign_in_required", "Signed out");
            var node = JsonNode.Parse(cur.Data)!;
            var actualEmail = node["fixture_email"]!.GetValue<string>();
            var email = (ForceWrongEmail is not null && actualEmail == EmailB) ? ForceWrongEmail : actualEmail;
            return Task.FromResult(new QueryObservation
            {
                Email = email,
                CliVersion = "1.5.15",
                QuotaReady = true,
                Snapshot = new QuotaSnapshot
                {
                    CapturedAt = DateTimeOffset.UtcNow.ToString("O"),
                    Quota = new() { ["gemini-weekly"] = new QuotaBucket { RemainingFraction = 0.78 } },
                },
            });
        }

        public Task<(QueryObservation Observation, LoginProfilePayload Renewed)> QueryProfileAsync(
            LoginProfilePayload payload, string? selectedPath = null, StateStore? store = null, CancellationToken ct = default)
        {
            _profileCalls++;
            if (!string.IsNullOrEmpty(ForceProfileErrorCode))
                throw new DomainException(ForceProfileErrorCode, "Simulated profile error");
            return Task.FromResult((new QueryObservation
            {
                Email = payload.Email,
                CliVersion = "1.5.15",
                QuotaReady = true,
                Snapshot = new QuotaSnapshot
                {
                    CapturedAt = DateTimeOffset.UtcNow.ToString("O"),
                    Quota = new() { ["gemini-weekly"] = new QuotaBucket { RemainingFraction = 0.65 } },
                },
            }, payload));
        }

        public Task<(QueryObservation Observation, LoginProfilePayload Payload)> QueryNewLoginAsync(
            WindowsCredentialData windows, string? selectedPath = null, StateStore? store = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<(QueryObservation Observation, LoginProfilePayload Payload)> AuthorizeIsolatedLoginAsync(
            string? selectedPath, StateStore store, QueryInterval interval,
            Func<string, CancellationToken, Task<string>> getAuthorizationCode,
            Action<LoginProgressEvent>? onProgress = null, string? expectedEmail = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
