using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgyTools.Core.Models;
using AgyTools.Core.Services;

namespace AgyTools.Cli;

/// <summary>
/// Non-interactive English CLI designed for AI agents, scripts, and Antigravity Stop hooks.
/// Always prints clean UTF-8 JSON to stdout and structured `code: message` errors to stderr.
/// Exit codes: 0 = success, 1 = runtime/domain error (or batch partial failure), 2 = invalid arguments/input.
/// </summary>
public static class CliRunner
{
    public static readonly HashSet<string> Commands = new(StringComparer.Ordinal)
    {
        "help", "probe", "verify-version", "accounts",
        "account-add", "account-rename", "account-remove",
        "accounts-export", "accounts-import",
        "refresh-usage",
        "profile-list", "profile-save", "profile-import", "profile-export", "profile-switch",
        "recovery-status", "recovery-restore", "recovery-abandon",
        "switch-guide",
        "update-status", "update-run",
        "conversations", "bindings", "bind", "unbind",
        "telegram-configure", "telegram-test",
        "hook-preview", "hook-stop", "hook-worker",
        "hook-install-preview", "hook-install", "hook-uninstall",
    };

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        TextReader? stdin = null,
        IAgyCliService? cliService = null,
        ICredentialSlot? credentialSlot = null,
        Func<string, CancellationToken, Task<long>>? telegramSender = null,
        CancellationToken cancellationToken = default)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        stdin ??= Console.In;
        try
        {
            if (stdout == Console.Out) Console.OutputEncoding = new UTF8Encoding(false);
            if (stdin == Console.In) Console.InputEncoding = new UTF8Encoding(false);
        }
        catch { }

        string? stateDir = null;
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--version")
            {
                stdout.WriteLine($"AgyTools {AppConstants.Version}");
                return 0;
            }
            if (a is "-h" or "--help")
            {
                stdout.WriteLine(HelpText());
                return 0;
            }
            if (a == "--state-dir")
            {
                if (i + 1 >= args.Length)
                {
                    stderr.WriteLine("invalid_arguments: --state-dir requires a directory path.");
                    return 2;
                }
                stateDir = args[++i];
                continue;
            }
            if (a == "--live") continue;
            rest.Add(a);
        }

        if (rest.Count == 0 || rest[0] == "help")
        {
            stdout.WriteLine(HelpText());
            return 0;
        }

        var cmd = rest[0];
        var cmdArgs = rest.Skip(1).ToArray();
        if (cmdArgs.Contains("-h") || cmdArgs.Contains("--help"))
        {
            stdout.WriteLine(HelpText());
            return 0;
        }

        var paths = new AppPaths(stateDir);
        using var logger = new SafeLogger(paths.LogsDirectory);
        var store = new StateStore(paths);
        var cli = cliService ?? new AgyCliService();
        var slot = credentialSlot ?? new WindowsCredentialSlot();
        var profiles = new ProfileService(store, cli, slot, logger);
        var transfer = new TransferService(store, profiles);
        var updater = new UpdaterService(store, cli, logger);
        var notify = new NotificationService(store, customSender: telegramSender);

        try
        {
            var (result, exitCode) = await DispatchAsync(cmd, cmdArgs, stdin, store, cli, slot, profiles, transfer, updater, notify, cancellationToken);
            if (result is not null)
            {
                var json = result is JsonNode node
                    ? node.ToJsonString(new JsonSerializerOptions { WriteIndented = false })
                    : JsonSerializer.Serialize(result, JsonOut);
                stdout.WriteLine(json);
            }
            return exitCode;
        }
        catch (DomainException ex)
        {
            stderr.WriteLine($"{ex.Code}: {ex.Message}");
            return ex.Code.StartsWith("invalid_", StringComparison.Ordinal) ? 2 : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"state_unavailable: {SafeLogger.Redact(ex.Message)}");
            return 1;
        }
    }

    private static async Task<(object? Output, int ExitCode)> DispatchAsync(
        string cmd, string[] args, TextReader stdin,
        StateStore store, IAgyCliService cli, ICredentialSlot slot,
        ProfileService profiles, TransferService transfer, UpdaterService updater,
        NotificationService notify, CancellationToken ct)
    {
        switch (cmd)
        {
            case "probe":
            {
                var agy = GetOption(args, "--agy") ?? store.ReadSnapshot().Preferences.SelectedCliPath;
                var info = await cli.ProbeAsync(agy, ct);
                return (new { path = info.Path, version = info.Version, mode = info.Mode, verified = cli.IsVersionVerified(info, store) }, 0);
            }
            case "verify-version":
            {
                var agy = GetOption(args, "--agy") ?? store.ReadSnapshot().Preferences.SelectedCliPath;
                var info = await cli.VerifyVersionCompatibilityAsync(agy, store, ct);
                return (new { path = info.Path, version = info.Version, verified = true }, 0);
            }
            case "switch-guide":
                return (new { command = "/logout", manual = true, steps = AppConstants.SwitchGuideSteps }, 0);

            case "accounts":
            {
                var doc = store.ReadSnapshot();
                var profMap = profiles.ListProfilesWithPreviousFlag();
                var list = store.ListAccounts().Select(a => new
                {
                    email = a.Email,
                    alias = a.Alias,
                    has_profile = profMap.ContainsKey(a.Email),
                    has_previous_profile = profMap.TryGetValue(a.Email, out var prev) && prev,
                    snapshot = a.Snapshot,
                }).ToList();
                return (new
                {
                    last_default_observation = doc.LastDefaultObservation,
                    intended_email = doc.Preferences.IntendedEmail,
                    recovery_pending = profiles.InspectRecovery() is not null,
                    accounts = list,
                }, 0);
            }
            case "account-add":
            {
                var pos = Positionals(args);
                if (pos.Count != 2) throw new DomainException("invalid_arguments", "Usage: account-add <email> <alias>");
                return (new { email = store.AddAccount(pos[0], pos[1]) }, 0);
            }
            case "account-rename":
            {
                var pos = Positionals(args);
                if (pos.Count != 2) throw new DomainException("invalid_arguments", "Usage: account-rename <email> <alias>");
                return (new { email = store.RenameAccount(pos[0], pos[1]) }, 0);
            }
            case "account-remove":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: account-remove <email>");
                store.RemoveAccount(pos[0]);
                return (new { removed = true }, 0);
            }
            case "accounts-export":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: accounts-export <file.zip>");
                var res = transfer.ExportAccountsZip(pos[0], replace: false);
                return (res, 0);
            }
            case "accounts-import":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: accounts-import <file.zip|file.json> [--keep-existing]");
                var overwrite = !HasFlag(args, "--keep-existing");
                if (pos[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    var payload = ProfileService.ReadExternalProfileFile(pos[0]);
                    var updated = profiles.SaveProfile(payload, imported: true, overwriteImported: overwrite);
                    return (new { email = payload.Email, updated }, 0);
                }
                var res = transfer.ImportAccountsZip(pos[0], overwriteProfiles: overwrite);
                return (res, 0);
            }
            case "refresh-usage":
            {
                var agy = GetOption(args, "--agy") ?? store.ReadSnapshot().Preferences.SelectedCliPath;
                var targetEmail = GetOption(args, "--email");
                var all = HasFlag(args, "--all");
                if (targetEmail is not null && all)
                    throw new DomainException("invalid_arguments", "--email and --all are mutually exclusive.");
                if (targetEmail is not null)
                {
                    var obs = await profiles.RefreshOneAsync(targetEmail, interval: null, selectedCli: agy, cancellationToken: ct);
                    return (obs, 0);
                }
                if (all)
                {
                    var emails = store.ListAccounts().Select(a => a.Email).ToList();
                    var report = await profiles.RefreshManyAsync(emails, new QueryInterval(store), agy, cancellationToken: ct);
                    return (report, report.Failed > 0 ? 1 : 0);
                }
                var defObs = await cli.QueryDefaultAsync(agy, store, ct);
                store.RecordDefaultObservation(defObs);
                return (defObs, 0);
            }
            case "profile-list":
            {
                var map = profiles.ListProfilesWithPreviousFlag();
                return (new { profiles = map.Keys.OrderBy(e => e).ToList() }, 0);
            }
            case "profile-save":
            {
                var expected = GetOption(args, "--expect-email");
                if (string.IsNullOrWhiteSpace(expected))
                    throw new DomainException("invalid_arguments", "Usage: profile-save --expect-email <email>");
                var (obs, payload) = await profiles.CaptureCurrentAsync(expected, cancellationToken: ct);
                store.RecordDefaultObservation(obs);
                var updated = profiles.SaveProfile(payload, verifySourceSlot: true);
                return (new { email = obs.Email, updated }, 0);
            }
            case "profile-import":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: profile-import <file>");
                var payload = ProfileService.ReadExternalProfileFile(pos[0]);
                var added = profiles.SaveProfile(payload, imported: true);
                return (new { email = payload.Email, added }, 0);
            }
            case "profile-export":
            {
                var pos = Positionals(args);
                if (pos.Count != 2) throw new DomainException("invalid_arguments", "Usage: profile-export <email> <file> [--previous]");
                profiles.ExportProfile(pos[0], pos[1], HasFlag(args, "--previous"));
                return (new { file = pos[1] }, 0);
            }
            case "profile-switch":
            {
                var pos = Positionals(args);
                var fromAcc = GetOption(args, "--from-account");
                var fromEmpty = HasFlag(args, "--from-empty");
                if (pos.Count != 1 || (fromAcc is null && !fromEmpty) || (fromAcc is not null && fromEmpty))
                    throw new DomainException("invalid_arguments", "Usage: profile-switch <email> (--from-account <email> | --from-empty)");
                var obs = await profiles.SwitchAsync(pos[0], fromEmpty ? null : fromAcc, cancellationToken: ct);
                return (new { email = obs.Email, identity_verified = true, quota_ready = obs.QuotaReady }, 0);
            }
            case "recovery-status":
                return (new { recovery = profiles.InspectRecovery(checkLiveSlot: true) }, 0);

            case "recovery-restore":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: recovery-restore <transaction_id>");
                var obs = await profiles.RestoreRecoveryAsync(pos[0], cancellationToken: ct);
                return (new { email = obs.Email, restored = true, quota_ready = obs.QuotaReady }, 0);
            }
            case "recovery-abandon":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: recovery-abandon <transaction_id>");
                profiles.AbandonRecovery(pos[0]);
                return (new { abandoned = pos[0] }, 0);
            }
            case "update-status":
            {
                var doc = store.ReadSnapshot();
                object cliInfo;
                List<RunningProcessInfo> running = [];
                try
                {
                    var p = await cli.ProbeAsync(doc.Preferences.SelectedCliPath, ct);
                    cliInfo = new { path = p.Path, version = p.Version, verified = cli.IsVersionVerified(p, store) };
                    running = updater.GetRunningProcesses(p.Path);
                }
                catch (DomainException ex)
                {
                    cliInfo = new { error = ex.Code };
                }
                return (new { cli = cliInfo, running_processes = running, last_update = doc.Preferences.LastUpdate }, 0);
            }
            case "update-run":
            {
                var agy = GetOption(args, "--agy");
                var rec = await updater.RunOfficialUpdateAsync(agy, HasFlag(args, "--allow-running"), cancellationToken: ct);
                return (rec, rec.Status is "updated" or "unchanged" ? 0 : 1);
            }
            case "conversations":
                return (new { conversations = NotificationService.DiscoverConversations() }, 0);

            case "bindings":
                return (new { bindings = store.ReadSnapshot().Bindings }, 0);

            case "bind":
            {
                var pos = Positionals(args);
                if (pos.Count != 2) throw new DomainException("invalid_arguments", "Usage: bind <conversation_uuid> <alias>");
                store.BindConversation(pos[0], pos[1]);
                return (new { conversation = Validation.ValidateConversationId(pos[0]), alias = Validation.ValidateLabel(pos[1]) }, 0);
            }
            case "unbind":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: unbind <conversation_uuid>");
                var removed = store.UnbindConversation(pos[0]);
                return (new { conversation = Validation.ValidateConversationId(pos[0]), removed }, 0);
            }
            case "telegram-configure":
            {
                var obj = ReadStdinObject(stdin);
                notify.Credentials.Save(obj["bot_token"]?.GetValue<string>() ?? "", obj["chat_id"]?.GetValue<string>() ?? "");
                return (new { configured = true }, 0);
            }
            case "telegram-test":
            {
                var res = await notify.SendTestAsync(send: HasFlag(args, "--send"), cancellationToken: ct);
                return (res, 0);
            }
            case "hook-preview":
            {
                var obj = ReadStdinObject(stdin);
                var res = await notify.HandleStopAsync(obj, send: false, cancellationToken: ct);
                return (res, 0);
            }
            case "hook-stop":
            {
                var obj = ReadStdinObject(stdin);
                var verdict = notify.EvaluateStopEvent(obj, checkEnabled: true);
                if (verdict["status"]?.GetValue<string>() == "ready")
                {
                    if (HasFlag(args, "--sync"))
                        await notify.HandleStopAsync(obj, send: true, cancellationToken: ct);
                    else
                        notify.SpawnDetachedWorker(obj);
                }
                return (new JsonObject { ["decision"] = "stop" }, 0);
            }
            case "hook-worker":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: hook-worker <payload_file>");
                JsonObject obj;
                try
                {
                    obj = JsonNode.Parse(File.ReadAllText(pos[0], Encoding.UTF8)) as JsonObject
                        ?? throw new DomainException("invalid_input", "Expected a JSON object payload.");
                }
                finally
                {
                    try { if (File.Exists(pos[0])) File.Delete(pos[0]); } catch { }
                }
                var res = await notify.HandleStopAsync(obj, send: true, cancellationToken: ct);
                return (res, 0);
            }
            case "hook-install-preview":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: hook-install-preview <workspace>");
                var plan = WorkspaceHookManager.PlanInstall(pos[0], store.Paths.RootDirectory);
                plan.Remove("proposed");
                return (plan, 0);
            }
            case "hook-install":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: hook-install <workspace>");
                return (WorkspaceHookManager.ApplyInstall(pos[0], store.Paths.RootDirectory), 0);
            }
            case "hook-uninstall":
            {
                var pos = Positionals(args);
                if (pos.Count != 1) throw new DomainException("invalid_arguments", "Usage: hook-uninstall <workspace>");
                return (WorkspaceHookManager.ApplyUninstall(pos[0]), 0);
            }
            default:
                throw new DomainException("invalid_command", $"Unknown command '{cmd}'. Run --help for usage.");
        }
    }

    private static JsonObject ReadStdinObject(TextReader stdin)
    {
        var raw = stdin.ReadToEnd();
        try
        {
            if (JsonNode.Parse(raw) is JsonObject obj) return obj;
        }
        catch { }
        throw new DomainException("invalid_input", "Expected a UTF-8 JSON object on stdin.");
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => a.Equals(flag, StringComparison.Ordinal));

    private static string? GetOption(string[] args, string option)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(option, StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length)
                    throw new DomainException("invalid_arguments", $"{option} requires a value.");
                return args[i + 1];
            }
        }
        return null;
    }

    private static List<string> Positionals(string[] args)
    {
        var valueOptions = new HashSet<string>(StringComparer.Ordinal) { "--agy", "--email", "--expect-email", "--from-account" };
        var result = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (valueOptions.Contains(args[i])) { i++; continue; }
            if (args[i].StartsWith('-')) continue;
            result.Add(args[i]);
        }
        return result;
    }

    public static string HelpText() => $$"""
        AgyTools {{AppConstants.Version}} - Windows management tool for Google Antigravity CLI (agy.exe)
        GUI: run without subcommands. CLI: English JSON output on stdout, errors on stderr.

        Global flags:
          --version                     Print version and exit
          --help, -h                    Show this help message
          --state-dir <dir>             Use an explicit state directory
          --tray                        Start GUI minimized in system tray

        Account & Quota commands:
          probe [--agy <path>]          Read installed agy.exe version and verification status
          verify-version [--agy <path>] Run read-only isolated compatibility check for a new agy.exe
          accounts                      List accounts, profile availability, and last quota snapshots
          account-add <email> <alias>   Add a local account record
          account-rename <email> <alias> Rename an account alias
          account-remove <email>        Remove a local account record
          refresh-usage [--email <e> | --all] [--agy <path>]
                                        Query default account, one isolated profile, or all saved profiles
          accounts-export <file.zip>    Export all accounts, raw login JSONs, and quota caches to a zip archive
          accounts-import <file> [--keep-existing]
                                        Import accounts from a .zip archive or a single login .json file (overwrites matching emails by default)

        Login Profile & Crash-Safe Switch commands:
          profile-list                  List emails with locally managed raw login JSON profiles
          profile-save --expect-email <email>
          profile-import <file>         Import a raw login JSON without changing system default login
          profile-export <email> <file> [--previous]
          profile-switch <email> (--from-account <email> | --from-empty)
          recovery-status               Inspect any unresolved credential switch transaction
          recovery-restore <tx_id>      Restore pre-switch credential and verify
          recovery-abandon <tx_id>      Archive recovery transaction and unlock switches
          switch-guide                  Print official manual /logout switch steps

        Update & Telegram Stop Hook commands:
          update-status                 Show CLI version, running agy.exe PIDs, and last update record
          update-run [--agy <path>] [--allow-running]
          conversations                 Discover recent Antigravity CLI conversation UUIDs
          bindings                      List bound conversations
          bind <uuid> <alias>           Bind a conversation UUID for Telegram notifications
          unbind <uuid>                 Remove a conversation binding
          telegram-configure            Read {"bot_token","chat_id"} JSON from stdin (DPAPI encrypted)
          telegram-test [--send]        Preview (default) or send a test Telegram notification
          hook-preview                  Evaluate a Stop hook JSON event from stdin (no send)
          hook-stop [--sync]            Antigravity Stop hook entry (prints {"decision":"stop"})
          hook-install-preview <dir>    Preview .agents/hooks.json changes for a workspace
          hook-install <dir>            Install workspace Stop hook with automatic backup
          hook-uninstall <dir>          Remove agytools-telegram from a workspace's .agents/hooks.json
        """;
}
