using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgyTools.Core.Models;
using AgyTools.Core.Services;

namespace AgyTools.Cli;

/// <summary>
/// Non-interactive, English JSON CLI designed for AI agents, scripts, and Antigravity Stop Hooks.
/// stdout: strict JSON (except --version / --help).
/// stderr: structured English error lines ("code: message").
/// exit codes: 0 = success, 1 = runtime/domain error, 2 = invalid arguments/usage.
/// </summary>
public static class CliRunner
{
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private static readonly HashSet<string> KnownCommands = new(StringComparer.Ordinal)
    {
        "probe", "verify-version", "switch-guide",
        "accounts", "account-add", "account-rename", "account-remove",
        "accounts-export", "accounts-import", "migrate-legacy",
        "refresh-usage",
        "profile-list", "profile-save", "profile-import", "profile-export", "profile-switch",
        "recovery-status", "recovery-restore", "recovery-abandon",
        "update-status", "update-run",
        "conversations", "bindings", "bind", "unbind",
        "telegram-configure", "telegram-test",
        "hook-preview", "hook-stop", "hook-worker",
        "hook-install-preview", "hook-install", "hook-uninstall",
        "help",
    };

    public static IReadOnlySet<string> Commands => KnownCommands;

    public static bool IsCliInvocation(string[] args) => ShouldRouteToCli(args);

    /// <summary>
    /// Decides whether the unified AgyTools executable should route to CliRunner (true) or the WPF GUI (false).
    /// Any malformed or duplicate --state-dir, CLI subcommand, help/version flag, or unknown flag routes to CLI
    /// so invalid invocations exit deterministically with code 2 instead of silently launching the GUI.
    /// </summary>
    public static bool ShouldRouteToCli(string[] args)
    {
        if (args.Length == 0) return false;

        var stateDirCount = 0;
        var hasSmoke = false;
        var hasOutput = false;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "--help" or "-h" or "--version")
                return true;

            if (a == "--state-dir")
            {
                stateDirCount++;
                if (stateDirCount > 1)
                    return true;
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
                    return true;
                i++;
                continue;
            }

            if (a == "--output")
            {
                if (hasOutput)
                    return true;
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
                    return true;
                hasOutput = true;
                i++;
                continue;
            }

            if (a == "--smoke")
            {
                hasSmoke = true;
                continue;
            }

            if (a is "--tray" or "--background" or "--live")
                continue;

            // Any subcommand, positional argument, or unknown flag routes to CLI.
            return true;
        }

        // --output is only valid for GUI smoke mode.
        if (hasOutput && !hasSmoke)
            return true;

        return false;
    }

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
        string? stateDir = null;
        var rest = new List<string>();
        var sawCommand = false;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!sawCommand)
            {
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
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine("invalid_arguments: --state-dir requires a directory path (not an option flag).");
                        return 2;
                    }
                    if (stateDir is not null)
                    {
                        stderr.WriteLine("invalid_arguments: Duplicate global option '--state-dir'.");
                        return 2;
                    }
                    stateDir = args[++i];
                    continue;
                }
                if (a == "--live") continue;
                if (a.StartsWith('-'))
                {
                    stderr.WriteLine($"invalid_arguments: Unknown global option '{a}'. Run --help for usage.");
                    return 2;
                }
                sawCommand = true;
            }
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
            // Recover or clean up staged login profile deletions left by an interrupted removal before any operation.
            try { profiles.RecoverStagedRemovals(); }
            catch (Exception ex) { logger.Warn($"staged profile recovery skipped: {ex.Message}"); }

            // P1-01: Auto-migrate legacy Python database when pointing at a legacy directory or first upgrading default store.
            if (cmd != "migrate-legacy")
            {
                try { LegacyPythonMigrationService.MigrateIfNeeded(store, profiles, logger); }
                catch (Exception ex) { logger.Warn($"auto legacy migration skipped: {ex.Message}"); }
            }

            var (result, exitCode) = await DispatchAsync(cmd, cmdArgs, stdin, store, cli, slot, profiles, transfer, updater, notify, logger, cancellationToken);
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
        NotificationService notify, SafeLogger logger, CancellationToken ct)
    {
        switch (cmd)
        {
            case "probe":
            {
                var parsed = CommandArgs.Parse(args, [], ["--agy"], 0, 0, "probe [--agy <path>]");
                var agy = parsed.GetValue("--agy") ?? store.ReadSnapshot().Preferences.SelectedCliPath;
                var info = await cli.ProbeAsync(agy, ct);
                return (new { path = info.Path, version = info.Version, mode = info.Mode, verified = cli.IsVersionVerified(info, store) }, 0);
            }
            case "verify-version":
            {
                var parsed = CommandArgs.Parse(args, [], ["--agy"], 0, 0, "verify-version [--agy <path>]");
                var agy = parsed.GetValue("--agy") ?? store.ReadSnapshot().Preferences.SelectedCliPath;
                var info = await cli.VerifyVersionCompatibilityAsync(agy, store, ct);
                return (new { path = info.Path, version = info.Version, verified = true }, 0);
            }
            case "switch-guide":
            {
                CommandArgs.Parse(args, [], [], 0, 0, "switch-guide");
                return (new { command = "/logout", manual = true, steps = AppConstants.SwitchGuideSteps }, 0);
            }
            case "migrate-legacy":
            {
                var parsed = CommandArgs.Parse(args, [], [], 0, 1, "migrate-legacy [<python_state_dir>]");
                var src = parsed.Positionals.Count == 1 ? parsed.Positionals[0] : store.Paths.LegacyPythonDirectory;
                var isInPlace = string.Equals(Path.GetFullPath(src), store.Paths.RootDirectory, StringComparison.OrdinalIgnoreCase);
                var res = LegacyPythonMigrationService.MigrateFromDirectory(
                    src, store, profiles, logger,
                    markDefaultMigrated: store.Paths.IsDefaultStoreDirectory || isInPlace);
                return (res, 0);
            }
            case "accounts":
            {
                CommandArgs.Parse(args, [], [], 0, 0, "accounts");
                var doc = store.ReadSnapshot();
                var list = store.ListAccounts().Select(a => new
                {
                    email = a.Email,
                    alias = a.Alias,
                    note = a.Note,
                    sort_order = a.SortOrder,
                    has_profile = doc.Profiles.ContainsKey(a.Email),
                    has_previous_profile = doc.Profiles.TryGetValue(a.Email, out var pe) && !string.IsNullOrEmpty(pe.Previous),
                    snapshot = a.Snapshot,
                }).ToList();
                return (new
                {
                    accounts = list,
                    last_default_observation = doc.LastDefaultObservation,
                    intended_email = doc.Preferences.IntendedEmail,
                    recovery = profiles.InspectRecovery(),
                }, 0);
            }
            case "account-add":
            {
                var parsed = CommandArgs.Parse(args, [], [], 2, 2, "account-add <email> <alias>");
                var email = store.AddAccount(parsed.Positionals[0], parsed.Positionals[1]);
                return (new { email }, 0);
            }
            case "account-rename":
            {
                var parsed = CommandArgs.Parse(args, [], [], 2, 2, "account-rename <email> <alias>");
                var email = store.RenameAccount(parsed.Positionals[0], parsed.Positionals[1]);
                return (new { email }, 0);
            }
            case "account-remove":
            {
                // P1-04: Share unified removal with GUI (clears account, quota cache, and active/previous login files).
                var parsed = CommandArgs.Parse(args, [], [], 1, 1, "account-remove <email>");
                var res = profiles.RemoveAccountComplete(parsed.Positionals[0]);
                return (new
                {
                    email = res.Email,
                    removed = true,
                    account_removed = res.AccountRemoved,
                    profile_removed = res.ProfileRemoved,
                    files_deleted = res.FilesDeleted,
                }, 0);
            }
            case "accounts-export":
            {
                var parsed = CommandArgs.Parse(args, [], [], 1, 1, "accounts-export <file.zip>");
                var res = transfer.ExportAccountsZip(parsed.Positionals[0], replace: false);
                return (res, 0);
            }
            case "accounts-import":
            {
                var parsed = CommandArgs.Parse(args, ["--keep-existing", "--overwrite-profiles"], [], 1, 1, "accounts-import <file.zip|file.json> [--keep-existing]");
                var overwrite = !parsed.HasFlag("--keep-existing");
                var file = parsed.Positionals[0];
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    var payload = ProfileService.ReadExternalProfileFile(file);
                    var updated = profiles.SaveProfile(payload, imported: true, overwriteImported: overwrite);
                    return (new { email = payload.Email, updated }, 0);
                }
                var res = transfer.ImportAccountsZip(file, overwriteProfiles: overwrite);
                return (res, 0);
            }
            case "refresh-usage":
            {
                // P1-03: Strict option validation rejects misspelled flags (e.g. --emial) and extra args before calling AGY.
                var parsed = CommandArgs.Parse(args, ["--all"], ["--email", "--agy"], 0, 0, "refresh-usage [--email <email> | --all] [--agy <path>]");
                var agy = parsed.GetValue("--agy") ?? store.ReadSnapshot().Preferences.SelectedCliPath;
                var targetEmail = parsed.GetValue("--email");
                var all = parsed.HasFlag("--all");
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
                CommandArgs.Parse(args, [], [], 0, 0, "profile-list");
                var map = profiles.ListProfilesWithPreviousFlag();
                return (new { profiles = map.Keys.OrderBy(e => e).ToList() }, 0);
            }
            case "profile-save":
            {
                var parsed = CommandArgs.Parse(args, [], ["--expect-email", "--agy"], 0, 0, "profile-save --expect-email <email> [--agy <path>]");
                var expected = parsed.GetValue("--expect-email");
                if (string.IsNullOrWhiteSpace(expected))
                    throw new DomainException("invalid_arguments", "Usage: profile-save --expect-email <email> [--agy <path>]");
                var agy = parsed.GetValue("--agy");
                var (obs, payload) = await profiles.CaptureCurrentAsync(expected, agy, cancellationToken: ct);
                store.RecordDefaultObservation(obs);
                var updated = profiles.SaveProfile(payload, verifySourceSlot: true);
                return (new { email = obs.Email, updated }, 0);
            }
            case "profile-import":
            {
                var parsed = CommandArgs.Parse(args, ["--keep-existing"], [], 1, 1, "profile-import <file> [--keep-existing]");
                var payload = ProfileService.ReadExternalProfileFile(parsed.Positionals[0]);
                var added = profiles.SaveProfile(payload, imported: true, overwriteImported: !parsed.HasFlag("--keep-existing"));
                return (new { email = payload.Email, added }, 0);
            }
            case "profile-export":
            {
                var parsed = CommandArgs.Parse(args, ["--previous"], [], 2, 2, "profile-export <email> <file> [--previous]");
                profiles.ExportProfile(parsed.Positionals[0], parsed.Positionals[1], parsed.HasFlag("--previous"));
                return (new { file = parsed.Positionals[1] }, 0);
            }
            case "profile-switch":
            {
                var parsed = CommandArgs.Parse(args, ["--from-empty"], ["--from-account", "--agy"], 1, 1, "profile-switch <email> (--from-account <email> | --from-empty) [--agy <path>]");
                var fromAcc = parsed.GetValue("--from-account");
                var fromEmpty = parsed.HasFlag("--from-empty");
                if ((fromAcc is null && !fromEmpty) || (fromAcc is not null && fromEmpty))
                    throw new DomainException("invalid_arguments", "Usage: profile-switch <email> (--from-account <email> | --from-empty)");
                var obs = await profiles.SwitchAsync(parsed.Positionals[0], fromEmpty ? null : fromAcc, parsed.GetValue("--agy"), cancellationToken: ct);
                return (new { email = obs.Email, identity_verified = true, quota_ready = obs.QuotaReady }, 0);
            }
            case "recovery-status":
            {
                CommandArgs.Parse(args, [], [], 0, 0, "recovery-status");
                return (new { recovery = profiles.InspectRecovery(checkLiveSlot: true) }, 0);
            }
            case "recovery-restore":
            {
                var parsed = CommandArgs.Parse(args, [], ["--agy"], 1, 1, "recovery-restore <transaction_id> [--agy <path>]");
                var obs = await profiles.RestoreRecoveryAsync(parsed.Positionals[0], parsed.GetValue("--agy"), cancellationToken: ct);
                return (new { email = obs.Email, restored = true, quota_ready = obs.QuotaReady }, 0);
            }
            case "recovery-abandon":
            {
                var parsed = CommandArgs.Parse(args, [], [], 1, 1, "recovery-abandon <transaction_id>");
                profiles.AbandonRecovery(parsed.Positionals[0]);
                return (new { abandoned = parsed.Positionals[0] }, 0);
            }
            case "update-status":
            {
                var parsed = CommandArgs.Parse(args, ["--check-online"], [], 0, 0, "update-status [--check-online]");
                var doc = store.ReadSnapshot();
                object cliInfo;
                string? installedVersion = null;
                List<RunningProcessInfo> running = [];
                try
                {
                    var p = await cli.ProbeAsync(doc.Preferences.SelectedCliPath, ct);
                    cliInfo = new { path = p.Path, version = p.Version, verified = cli.IsVersionVerified(p, store) };
                    installedVersion = p.Version;
                    running = updater.GetRunningProcesses(p.Path);
                }
                catch (DomainException ex)
                {
                    cliInfo = new { error = ex.Code };
                }
                if (parsed.HasFlag("--check-online"))
                {
                    var online = installedVersion is null
                        ? new AgyUpdateAvailability("not_checked")
                        : await updater.CheckAvailableUpdateAsync(installedVersion, ct);
                    return (new { cli = cliInfo, running_processes = running, last_update = doc.Preferences.LastUpdate, online_update = online }, 0);
                }
                return (new { cli = cliInfo, running_processes = running, last_update = doc.Preferences.LastUpdate }, 0);
            }
            case "update-run":
            {
                var parsed = CommandArgs.Parse(args, ["--allow-running"], ["--agy"], 0, 0, "update-run [--agy <path>] [--allow-running]");
                var rec = await updater.RunOfficialUpdateAsync(parsed.GetValue("--agy"), parsed.HasFlag("--allow-running"), cancellationToken: ct);
                return (rec, rec.Status is "updated" or "unchanged" ? 0 : 1);
            }
            case "conversations":
            {
                CommandArgs.Parse(args, [], [], 0, 0, "conversations");
                return (new { conversations = NotificationService.DiscoverConversations() }, 0);
            }
            case "bindings":
            {
                CommandArgs.Parse(args, [], [], 0, 0, "bindings");
                return (new { bindings = store.ReadSnapshot().Bindings }, 0);
            }
            case "bind":
            {
                var parsed = CommandArgs.Parse(args, [], [], 2, 2, "bind <conversation_uuid> <alias>");
                store.BindConversation(parsed.Positionals[0], parsed.Positionals[1]);
                return (new { conversation = Validation.ValidateConversationId(parsed.Positionals[0]), alias = Validation.ValidateLabel(parsed.Positionals[1]) }, 0);
            }
            case "unbind":
            {
                var parsed = CommandArgs.Parse(args, [], [], 1, 1, "unbind <conversation_uuid>");
                var removed = store.UnbindConversation(parsed.Positionals[0]);
                return (new { conversation = Validation.ValidateConversationId(parsed.Positionals[0]), removed }, 0);
            }
            case "telegram-configure":
            {
                CommandArgs.Parse(args, [], [], 0, 0, "telegram-configure");
                var obj = ReadStdinObject(stdin);
                notify.Credentials.Save(obj["bot_token"]?.GetValue<string>() ?? "", obj["chat_id"]?.GetValue<string>() ?? "");
                return (new { configured = true }, 0);
            }
            case "telegram-test":
            {
                var parsed = CommandArgs.Parse(args, ["--send"], [], 0, 0, "telegram-test [--send]");
                var res = await notify.SendTestAsync(send: parsed.HasFlag("--send"), cancellationToken: ct);
                return (res, 0);
            }
            case "hook-preview":
            {
                CommandArgs.Parse(args, [], [], 0, 0, "hook-preview");
                var obj = ReadStdinObject(stdin);
                var res = await notify.HandleStopAsync(obj, send: false, cancellationToken: ct);
                return (res, 0);
            }
            case "hook-stop":
            {
                var parsed = CommandArgs.Parse(args, ["--sync"], [], 0, 0, "hook-stop [--sync]");
                var obj = ReadStdinObject(stdin);
                var verdict = notify.EvaluateStopEvent(obj, checkEnabled: true);
                if (verdict["status"]?.GetValue<string>() == "ready")
                {
                    if (parsed.HasFlag("--sync"))
                        await notify.HandleStopAsync(obj, send: true, cancellationToken: ct);
                    else
                        notify.SpawnDetachedWorker(obj);
                }
                return (new JsonObject { ["decision"] = "stop" }, 0);
            }
            case "hook-worker":
            {
                var parsed = CommandArgs.Parse(args, [], [], 1, 1, "hook-worker <payload_file>");
                var file = parsed.Positionals[0];
                JsonObject obj;
                try
                {
                    obj = JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)) as JsonObject
                        ?? throw new DomainException("invalid_input", "Expected a JSON object payload.");
                }
                finally
                {
                    try { if (File.Exists(file)) File.Delete(file); } catch { }
                }
                var res = await notify.HandleStopAsync(obj, send: true, cancellationToken: ct);
                return (res, 0);
            }
            case "hook-install-preview":
            {
                var parsed = CommandArgs.Parse(args, [], [], 1, 1, "hook-install-preview <workspace>");
                var plan = WorkspaceHookManager.PlanInstall(parsed.Positionals[0], store.Paths.RootDirectory);
                plan.Remove("proposed");
                return (plan, 0);
            }
            case "hook-install":
            {
                var parsed = CommandArgs.Parse(args, [], [], 1, 1, "hook-install <workspace>");
                return (WorkspaceHookManager.ApplyInstall(parsed.Positionals[0], store.Paths.RootDirectory), 0);
            }
            case "hook-uninstall":
            {
                var parsed = CommandArgs.Parse(args, [], [], 1, 1, "hook-uninstall <workspace>");
                return (WorkspaceHookManager.ApplyUninstall(parsed.Positionals[0]), 0);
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

    private sealed class CommandArgs
    {
        private readonly HashSet<string> _flags = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public List<string> Positionals { get; } = [];

        public bool HasFlag(string flag) => _flags.Contains(flag);
        public string? GetValue(string option) => _values.TryGetValue(option, out var v) ? v : null;

        public static CommandArgs Parse(
            string[] args,
            string[] allowedFlags,
            string[] allowedValueOptions,
            int minPositional,
            int maxPositional,
            string usage)
        {
            var flagSet = new HashSet<string>(allowedFlags, StringComparer.Ordinal);
            var valSet = new HashSet<string>(allowedValueOptions, StringComparer.Ordinal);
            var parsed = new CommandArgs();
            for (var i = 0; i < args.Length; i++)
            {
                var tok = args[i];
                if (valSet.Contains(tok))
                {
                    if (i + 1 >= args.Length)
                        throw new DomainException("invalid_arguments", $"{tok} requires a value. Usage: {usage}");
                    var next = args[++i];
                    if (string.IsNullOrWhiteSpace(next) || next.StartsWith('-'))
                        throw new DomainException("invalid_arguments", $"{tok} requires a non-option value. Usage: {usage}");
                    if (!parsed._values.TryAdd(tok, next))
                        throw new DomainException("invalid_arguments", $"Duplicate option '{tok}'. Usage: {usage}");
                }
                else if (flagSet.Contains(tok))
                {
                    parsed._flags.Add(tok);
                }
                else if (tok.StartsWith('-'))
                {
                    throw new DomainException("invalid_arguments", $"Unknown option '{tok}'. Usage: {usage}");
                }
                else
                {
                    parsed.Positionals.Add(tok);
                }
            }
            if (parsed.Positionals.Count < minPositional || parsed.Positionals.Count > maxPositional)
                throw new DomainException("invalid_arguments", $"Invalid argument count ({parsed.Positionals.Count}). Usage: {usage}");
            return parsed;
        }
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
          account-remove <email>        Remove account record, quota cache, and managed login profiles
          refresh-usage [--email <e> | --all] [--agy <path>]
                                        Query default account, one isolated profile, or all saved profiles
          accounts-export <file.zip>    Export all accounts, raw login JSONs, and quota caches to a zip archive
          accounts-import <file> [--keep-existing]
                                        Import accounts from a .zip archive or a single login .json file (overwrites matching emails by default)
          migrate-legacy [<python_dir>] Non-destructively migrate accounts, active+previous logins, bindings & settings from Python prototype.sqlite3

        Login Profile & Crash-Safe Switch commands:
          profile-list                  List emails with locally managed raw login JSON profiles
          profile-save --expect-email <email> [--agy <path>]
          profile-import <file> [--keep-existing]
          profile-export <email> <file> [--previous]
          profile-switch <email> (--from-account <email> | --from-empty) [--agy <path>]
          recovery-status               Inspect any unresolved credential switch transaction
          recovery-restore <tx_id> [--agy <path>]
          recovery-abandon <tx_id>      Archive recovery transaction and unlock switches
          switch-guide                  Print official manual /logout switch steps

        Update & Telegram Stop Hook commands:
          update-status [--check-online]
                                        Show installed version and update history; optionally check the Windows release channel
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
