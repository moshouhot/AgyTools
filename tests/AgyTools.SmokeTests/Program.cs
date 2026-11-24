using System.IO.Compression;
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
        Assert(!AgyCliService.IsAllowedVerificationUrl("https://evil.example/verify"), "evil URL must be rejected");
        Assert(AgyCliService.IsAllowedAuthorizationUrl("https://accounts.google.com/o/oauth2/auth?client_id=1"), "valid oauth url");
        Assert(!AgyCliService.IsAllowedAuthorizationUrl("https://accounts.google.com.evil/o/oauth2/auth?a=1"), "evil oauth url");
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

        // Once unlocked, account-remove cleanly deletes BOTH files + index while leaving live slot untouched!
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
        Assert(Directory.GetFiles(loginsDir, "*.json").Length == 0, "P1-04 plaintext login files remained on disk");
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
        private readonly FakeSlot _slot;
        public string? ForceWrongEmail { get; set; }
        public int? FailAfterCalls { get; set; }
        public Action? OnQueryDefault { get; set; }
        private int _calls;
        public int Calls => _calls;
        public void ResetCalls() => _calls = 0;

        public FakeCli(FakeSlot slot) => _slot = slot;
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
            LoginProfilePayload payload, string? selectedPath = null, StateStore? store = null, CancellationToken ct = default) =>
            Task.FromResult((new QueryObservation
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
