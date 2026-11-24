using System.IO.Compression;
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
            await Run("Crash-safe switch, rollback, recovery lock, restore & abandon", () => TestSwitchAndRecoveryAsync(root));
            await Run("Full account zip export/import (raw JSON logins + snapshots) & zip-slip guard", () => TestTransferAsync(root));
            await Run("Updater running-process guard & status classification", () => TestUpdaterAsync(root));
            await Run("Telegram DPAPI creds, Stop contract, transcript turn key, unknown-first dedupe & workspace hooks", () => TestTelegramAndHooksAsync(root));
            await Run("QuotaAlertTracker depletion, recovery & no spam", TestQuotaAlertsAsync);
            await Run("English AI CLI contract (JSON stdout, exit codes, stdin/stdout, no leaks)", () => TestCliContractAsync(root));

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

    private static LoginProfilePayload Sample(string email, int gen = 1) => new()
    {
        Format = AppConstants.WindowsLoginFormat,
        Email = email,
        Windows = new WindowsCredentialData
        {
            Persist = 2,
            User = "fixture",
            Data = JsonSerializer.Serialize(new
            {
                token = new { refresh_token = $"synthetic-{email}-{gen}" },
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
            ["executionNum"] = 1,
            ["transcriptPath"] = txFile,
            ["lastUserInput"] = "SECRET_PROMPT",
        };
        var r1 = await svc.HandleStopAsync(evt, send: true);
        Assert(r1["status"]?.GetValue<string>() == "unknown" && sentCount == 1, "first attempt should record unknown");
        var r2 = await svc.HandleStopAsync(evt, send: true);
        Assert(r2["reason"]?.GetValue<string>() == "already_attempted" && sentCount == 1, "unknown must NEVER auto-retry");

        // New turn in transcript gets distinct turn key even with executionNum=1 after restart
        File.AppendAllText(txFile, "{\"turn\":2}\n");
        var svcOk = new NotificationService(store, customSender: (_, _) => Task.FromResult(555L));
        var r3 = await svcOk.HandleStopAsync(evt, send: true);
        Assert(r3["status"]?.GetValue<string>() == "sent" && r3["message_id"]?.GetValue<long>() == 555L, "second turn should send");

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
            JsonSerializer.Serialize(new { conversationId = DemoCid, terminationReason = "NO_TOOL_CALL", fullyIdle = true }));
        Assert(rcHook == 0 && JsonNode.Parse(outHook)!["decision"]!.GetValue<string>() == "stop", "cli hook-stop failed");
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
        private int _calls;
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
