using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public sealed record LegacyMigrationResult(
    bool Migrated,
    bool Completed,
    string? SourceDirectory,
    int AccountsAdded,
    int SnapshotsImported,
    int ProfilesAdded,
    int PreviousProfilesAdded,
    int ProfilesSkipped,
    int ProfilesFailed,
    int BindingsAdded,
    int SettingsMigrated,
    bool TelegramCredentialsCopied,
    string Message);

/// <summary>
/// Zero-dependency, non-destructive one-time & repeatable migrator from Python v1.0.0
/// (`prototype.sqlite3` + `logins/*.json` + `agy-path.txt` + `telegram/credentials.json` + `verified-versions.json`)
/// into the C# JSON store. Uses Windows built-in `winsqlite3.dll` on a temp snapshot copy so the
/// legacy database is never modified or locked.
/// </summary>
public static class LegacyPythonMigrationService
{
    /// <summary>
    /// Migration completion schema version. v1.2.0 / early v1.2.1 wrote unversioned (0) completion flags
    /// that could miss failed active/previous profiles or agy-path.txt; version 2 triggers an automatic
    /// idempotent repair pass that respects RemovedEmails and only completes when all eligible data succeeds.
    /// </summary>
    public const int CurrentMigrationVersion = 2;

    private const int SqliteOpenReadOnly = 0x00000001;
    private const int SqliteOk = 0;
    private const int SqliteRow = 100;

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2(byte[] filenameUtf8, out IntPtr db, int flags, IntPtr vfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close(IntPtr db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sqlUtf8, int nByte, out IntPtr stmt, out IntPtr tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_step(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_column_bytes(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_finalize(IntPtr stmt);

    private static bool IsMigrationCompleted(AppPreferences prefs) =>
        prefs.LegacyPythonMigrated && prefs.LegacyPythonMigrationVersion >= CurrentMigrationVersion;

    public static LegacyMigrationResult MigrateIfNeeded(StateStore store, ProfileService profiles, SafeLogger? logger = null)
    {
        var paths = store.Paths;
        var hasStateFile = File.Exists(paths.StateFile);
        var prefs = hasStateFile ? store.ReadSnapshot().Preferences : null;
        if (prefs is not null && IsMigrationCompleted(prefs))
        {
            return new LegacyMigrationResult(false, true, null, 0, 0, 0, 0, 0, 0, 0, 0, false, "No legacy Python database migration needed.");
        }

        // Priority 1: If state.json already recorded a legacy migration source that has not completed CurrentMigrationVersion
        // (e.g. upgraded from v1.2.0 or retrying a partial migration), always resume/repair from that recorded source so a
        // sibling default legacy DB at %LOCALAPPDATA%\AgyTools\live never hijacks it.
        if (prefs is not null && !string.IsNullOrWhiteSpace(prefs.LegacyPythonMigrationSource))
        {
            var recordedDir = Path.GetFullPath(prefs.LegacyPythonMigrationSource);
            var recordedDb = Path.Combine(recordedDir, "prototype.sqlite3");
            if (File.Exists(recordedDb))
            {
                return MigrateFromDirectory(recordedDir, store, profiles, logger, markDefaultMigrated: true);
            }
            return new LegacyMigrationResult(false, true, null, 0, 0, 0, 0, 0, 0, 0, 0, false, "Recorded legacy Python database is no longer present.");
        }

        // Priority 2: Caller pointed --state-dir directly at a legacy Python state directory containing prototype.sqlite3.
        var inPlaceDb = Path.Combine(paths.RootDirectory, "prototype.sqlite3");
        if (File.Exists(inPlaceDb))
        {
            return MigrateFromDirectory(paths.RootDirectory, store, profiles, logger, markDefaultMigrated: true);
        }

        // Priority 3: Default C# store upgrading from default Python %LOCALAPPDATA%\AgyTools\live.
        if (paths.IsDefaultStoreDirectory && File.Exists(paths.LegacyPythonDbFile))
        {
            return MigrateFromDirectory(paths.LegacyPythonDirectory, store, profiles, logger, markDefaultMigrated: true);
        }

        return new LegacyMigrationResult(false, true, null, 0, 0, 0, 0, 0, 0, 0, 0, false, "No legacy Python database migration needed.");
    }

    public static LegacyMigrationResult MigrateFromDirectory(
        string legacyDirectory,
        StateStore store,
        ProfileService profiles,
        SafeLogger? logger = null,
        bool markDefaultMigrated = false)
    {
        var srcDir = Path.GetFullPath(legacyDirectory);
        var srcDb = Path.Combine(srcDir, "prototype.sqlite3");
        if (!File.Exists(srcDb))
            throw new DomainException("legacy_missing", $"Legacy Python database not found at '{srcDb}'.");

        var tempDir = Path.Combine(Path.GetTempPath(), "AgyTools-Migrate-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            // Snapshot copy guarantees the original Python database + WAL/SHM are never mutated or locked.
            var copyDb = Path.Combine(tempDir, "prototype.sqlite3");
            File.Copy(srcDb, copyDb, overwrite: true);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var side = srcDb + suffix;
                if (File.Exists(side))
                {
                    try { File.Copy(side, copyDb + suffix, overwrite: true); } catch { }
                }
            }

            var accounts = new List<(string Email, string Alias, string? SnapshotJson, string? FirstSeen)>();
            var legacyProfiles = new List<(string Email, string Active, string? Previous)>();
            var bindings = new List<(string Conversation, string Alias)>();
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);

            var dbPathBytes = Encoding.UTF8.GetBytes(copyDb + "\0");
            var rc = sqlite3_open_v2(dbPathBytes, out var db, SqliteOpenReadOnly, IntPtr.Zero);
            if (rc != SqliteOk || db == IntPtr.Zero)
                throw new DomainException("legacy_unreadable", $"Could not open legacy SQLite database (code {rc}).");
            try
            {
                var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                QueryRows(db, "SELECT name FROM sqlite_master WHERE type='table'", 1, row =>
                {
                    if (!string.IsNullOrEmpty(row[0])) tables.Add(row[0]!);
                });

                if (tables.Contains("accounts"))
                {
                    var hasFirstSeen = false;
                    QueryRows(db, "PRAGMA table_info(accounts)", 2, row =>
                    {
                        if (string.Equals(row[1], "first_seen", StringComparison.OrdinalIgnoreCase))
                            hasFirstSeen = true;
                    });
                    var sql = hasFirstSeen
                        ? "SELECT email, alias, snapshot, first_seen FROM accounts ORDER BY COALESCE(first_seen, ''), rowid"
                        : "SELECT email, alias, snapshot, '' FROM accounts ORDER BY rowid";
                    QueryRows(db, sql, 4, row =>
                    {
                        if (!string.IsNullOrWhiteSpace(row[0]))
                            accounts.Add((row[0]!, row[1] ?? "", row[2], row[3]));
                    });
                }

                if (tables.Contains("login_profiles"))
                {
                    QueryRows(db, "SELECT email, active, previous FROM login_profiles", 3, row =>
                    {
                        if (!string.IsNullOrWhiteSpace(row[0]) && !string.IsNullOrWhiteSpace(row[1]))
                            legacyProfiles.Add((row[0]!, row[1]!, row[2]));
                    });
                }

                if (tables.Contains("bindings"))
                {
                    QueryRows(db, "SELECT conversation, alias FROM bindings", 2, row =>
                    {
                        if (!string.IsNullOrWhiteSpace(row[0]) && !string.IsNullOrWhiteSpace(row[1]))
                            bindings.Add((row[0]!, row[1]!));
                    });
                }

                if (tables.Contains("metadata"))
                {
                    QueryRows(db, "SELECT key, value FROM metadata", 2, row =>
                    {
                        if (!string.IsNullOrWhiteSpace(row[0]) && row[1] is not null)
                            metadata[row[0]!] = row[1]!;
                    });
                }
            }
            finally
            {
                _ = sqlite3_close(db);
            }

            // Read Python's manually selected agy.exe path from agy-path.txt (prototype/live.py:32-51)
            string? legacyCliPath = null;
            var agyPathFile = Path.Combine(srcDir, "agy-path.txt");
            if (File.Exists(agyPathFile))
            {
                try
                {
                    var rawPath = File.ReadAllText(agyPathFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrWhiteSpace(rawPath) && Path.IsPathRooted(rawPath) &&
                        Path.GetFileName(rawPath).Equals("agy.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        legacyCliPath = rawPath;
                    }
                }
                catch { }
            }
            if (string.IsNullOrWhiteSpace(legacyCliPath) &&
                metadata.TryGetValue("setting:cli_path", out var metaCli) &&
                !string.IsNullOrWhiteSpace(metaCli))
            {
                legacyCliPath = metaCli.Trim();
            }

            var accountsAdded = 0;
            var snapshotsImported = 0;
            var bindingsAdded = 0;
            var settingsMigrated = 0;
            var removedEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skipAutoEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            store.Mutate(doc =>
            {
                // Preserve explicitly removed accounts so repeated migration NEVER resurrects them!
                foreach (var r in doc.RemovedEmails) removedEmails.Add(r);
                foreach (var s in doc.SkipAutoEmails) skipAutoEmails.Add(s);

                var isFreshStore = doc.Accounts.Count == 0 && doc.Profiles.Count == 0 &&
                                   doc.Bindings.Count == 0 && doc.RemovedEmails.Count == 0;
                var existingEmails = doc.Accounts.Select(a => a.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);

                for (var i = 0; i < accounts.Count; i++)
                {
                    var (rawEmail, rawAlias, snapJson, firstSeen) = accounts[i];
                    string email;
                    try { email = Validation.NormalizeEmail(rawEmail); } catch { continue; }

                    // Respect user's explicit removal in the C# store
                    if (doc.RemovedEmails.Contains(email)) continue;

                    var alias = string.IsNullOrWhiteSpace(rawAlias) ? Validation.DefaultAliasForEmail(email) : rawAlias.Trim();
                    if (existingEmails.Add(email))
                    {
                        doc.Accounts.Add(new AccountEntry
                        {
                            Email = email,
                            Alias = alias,
                            FirstSeen = string.IsNullOrWhiteSpace(firstSeen)
                                ? DateTimeOffset.UtcNow.AddTicks(i).ToString("O")
                                : firstSeen,
                        });
                        accountsAdded++;
                    }
                    if (!string.IsNullOrWhiteSpace(snapJson))
                    {
                        try
                        {
                            var snap = JsonSerializer.Deserialize<QuotaSnapshot>(snapJson, AtomicFiles.JsonIndented);
                            if (snap is not null && !string.IsNullOrWhiteSpace(snap.CapturedAt) &&
                                StateStore.RecordQuotaUnsafe(doc, email, snap))
                            {
                                snapshotsImported++;
                            }
                        }
                        catch { }
                    }
                }

                foreach (var (rawCid, rawAlias) in bindings)
                {
                    try
                    {
                        var cid = Validation.ValidateConversationId(rawCid);
                        var alias = Validation.ValidateLabel(rawAlias);
                        if (!doc.Bindings.Any(b => b.Conversation.Equals(cid, StringComparison.OrdinalIgnoreCase)))
                        {
                            doc.Bindings.Add(new ConversationBinding { Conversation = cid, Alias = alias });
                            bindingsAdded++;
                        }
                    }
                    catch { }
                }

                // Migrate metadata settings without clobbering already-configured C# store settings
                if (metadata.TryGetValue("last_default_observation", out var lastDefJson))
                {
                    try
                    {
                        var rec = JsonSerializer.Deserialize<DefaultObservationRecord>(lastDefJson, AtomicFiles.JsonIndented);
                        if (rec is not null && !string.IsNullOrWhiteSpace(rec.Email))
                        {
                            var normDef = Validation.NormalizeEmail(rec.Email);
                            if (!doc.RemovedEmails.Contains(normDef) &&
                                (doc.LastDefaultObservation is null ||
                                 string.CompareOrdinal(rec.CapturedAt, doc.LastDefaultObservation.CapturedAt) > 0))
                            {
                                doc.LastDefaultObservation = new DefaultObservationRecord
                                {
                                    Email = normDef,
                                    CapturedAt = rec.CapturedAt,
                                };
                            }
                        }
                    }
                    catch { }
                }

                if (metadata.TryGetValue("profiles:intended", out var intended) && string.IsNullOrWhiteSpace(doc.Preferences.IntendedEmail))
                {
                    try
                    {
                        var normInt = Validation.NormalizeEmail(intended);
                        if (!doc.RemovedEmails.Contains(normInt))
                        {
                            doc.Preferences.IntendedEmail = normInt;
                            settingsMigrated++;
                        }
                    }
                    catch { }
                }
                if (metadata.TryGetValue("setting:last_query_finished", out var lqf) &&
                    double.TryParse(lqf, System.Globalization.CultureInfo.InvariantCulture, out var epoch) &&
                    epoch > doc.Preferences.LastQueryFinishedUnix)
                {
                    doc.Preferences.LastQueryFinishedUnix = epoch;
                }
                if (metadata.TryGetValue("setting:telegram_last_workspace", out var ws) &&
                    string.IsNullOrWhiteSpace(doc.Preferences.TelegramLastWorkspace) && !string.IsNullOrWhiteSpace(ws))
                {
                    doc.Preferences.TelegramLastWorkspace = ws;
                    settingsMigrated++;
                }
                if (!string.IsNullOrWhiteSpace(legacyCliPath) && string.IsNullOrWhiteSpace(doc.Preferences.SelectedCliPath))
                {
                    doc.Preferences.SelectedCliPath = legacyCliPath;
                    settingsMigrated++;
                }

                if (isFreshStore)
                {
                    if (metadata.TryGetValue("setting:order_mode", out var om) && om is "fixed" or "current_first")
                    {
                        doc.Preferences.OrderMode = om;
                        settingsMigrated++;
                    }
                    if (metadata.TryGetValue("setting:minimize_to_tray", out var mtt))
                    {
                        doc.Preferences.MinimizeToTray = mtt == "on";
                        settingsMigrated++;
                    }
                    if (metadata.TryGetValue("setting:auto_refresh", out var ar))
                    {
                        doc.Preferences.AutoRefreshEnabled = ar != "off";
                        settingsMigrated++;
                    }
                    if (metadata.TryGetValue("setting:auto_refresh_minutes", out var arm) && int.TryParse(arm, out var mins))
                    {
                        doc.Preferences.AutoRefreshMinutes = Math.Clamp(mins, 2, 60);
                        settingsMigrated++;
                    }
                    if (metadata.TryGetValue("setting:quota_alerts", out var qa))
                    {
                        doc.Preferences.QuotaAlertsEnabled = qa != "off";
                        settingsMigrated++;
                    }
                    if (metadata.TryGetValue("setting:telegram_enabled", out var te))
                    {
                        doc.Preferences.TelegramEnabled = te == "on";
                        settingsMigrated++;
                    }
                }
            });

            // Migrate verified-versions.json if present
            var legacyVerified = Path.Combine(srcDir, "verified-versions.json");
            if (File.Exists(legacyVerified))
            {
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(legacyVerified)) as JsonObject;
                    if (node is not null)
                    {
                        store.Mutate(doc =>
                        {
                            foreach (var kv in node)
                            {
                                if (doc.VerifiedVersions.ContainsKey(kv.Key) || kv.Value is not JsonObject v) continue;
                                doc.VerifiedVersions[kv.Key] = new VerifiedVersionEntry
                                {
                                    Path = v["path"]?.GetValue<string>() ?? "",
                                    Size = v["size"]?.GetValue<long>() ?? 0,
                                    VerifiedAt = v["verified_at"]?.GetValue<string>() ?? StateStore.NowStamp(),
                                };
                            }
                        });
                    }
                }
                catch { }
            }

            // Migrate managed login profiles (both active AND previous) as raw plaintext JSON.
            // Track transient/unreadable failures separately from intentional skips so LegacyPythonMigrated
            // is ONLY marked true once all eligible profiles actually migrate!
            var legacyLoginsDir = Path.Combine(srcDir, "logins");
            var profilesAdded = 0;
            var prevProfilesAdded = 0;
            var profilesSkipped = 0;
            var profilesFailed = 0;
            var existingProfs = profiles.ListProfilesWithPreviousFlag();
            foreach (var (rawEmail, activeIdent, prevIdent) in legacyProfiles)
            {
                string email;
                try { email = Validation.NormalizeEmail(rawEmail); } catch { profilesSkipped++; continue; }

                // Never resurrect an account/profile the user explicitly removed in C#
                if (removedEmails.Contains(email) || skipAutoEmails.Contains(email))
                {
                    profilesSkipped++;
                    continue;
                }
                if (existingProfs.TryGetValue(email, out var hasPrevious))
                {
                    // If Active already exists and either Previous is also present or legacy has no previous, skip.
                    if (hasPrevious || string.IsNullOrWhiteSpace(prevIdent))
                    {
                        profilesSkipped++;
                        continue;
                    }

                    // Active migrated earlier (e.g. previous file was locked on first pass or missed by v1.2.0):
                    // attempt to backfill Previous without overwriting Active, and fail completion if still unreadable.
                    var backfillPrevPath = Path.Combine(legacyLoginsDir, prevIdent + ".json");
                    if (!File.Exists(backfillPrevPath))
                    {
                        profilesFailed++;
                        logger?.Warn($"legacy previous profile missing for {email}: {prevIdent}.json");
                        continue;
                    }
                    try
                    {
                        var backfillPrev = ProfileService.ReadExternalProfileFile(backfillPrevPath);
                        if (!backfillPrev.Email.Equals(email, StringComparison.OrdinalIgnoreCase))
                        {
                            profilesFailed++;
                            continue;
                        }
                        if (profiles.BackfillLegacyPreviousProfile(email, backfillPrev))
                            prevProfilesAdded++;
                        else
                            profilesSkipped++;
                    }
                    catch (Exception ex)
                    {
                        profilesFailed++;
                        logger?.Warn($"legacy previous profile backfill failed for {email}: {ex.Message}");
                    }
                    continue;
                }

                var activePath = Path.Combine(legacyLoginsDir, activeIdent + ".json");
                if (!File.Exists(activePath))
                {
                    profilesFailed++;
                    logger?.Warn($"legacy active profile missing for {email}: {activeIdent}.json");
                    continue;
                }

                try
                {
                    var activePayload = ProfileService.ReadExternalProfileFile(activePath);
                    if (!activePayload.Email.Equals(email, StringComparison.OrdinalIgnoreCase))
                    {
                        profilesFailed++;
                        continue;
                    }

                    LoginProfilePayload? prevPayload = null;
                    var prevReadFailed = false;
                    if (!string.IsNullOrWhiteSpace(prevIdent))
                    {
                        var prevPath = Path.Combine(legacyLoginsDir, prevIdent + ".json");
                        if (File.Exists(prevPath))
                        {
                            try
                            {
                                var candidate = ProfileService.ReadExternalProfileFile(prevPath);
                                if (candidate.Email.Equals(email, StringComparison.OrdinalIgnoreCase))
                                    prevPayload = candidate;
                                else
                                    prevReadFailed = true;
                            }
                            catch (Exception ex)
                            {
                                prevReadFailed = true;
                                logger?.Warn($"legacy previous profile unreadable for {email}: {ex.Message}");
                            }
                        }
                        else
                        {
                            prevReadFailed = true;
                        }
                    }

                    var (addedActive, addedPrev) = profiles.ImportLegacyProfilePair(email, prevPayload, activePayload);
                    if (addedActive) profilesAdded++;
                    if (addedPrev) prevProfilesAdded++;
                    if (prevReadFailed) profilesFailed++;
                }
                catch (Exception ex)
                {
                    profilesFailed++;
                    logger?.Warn($"legacy profile migration failed for {email}: {ex.Message}");
                }
            }

            // Copy Telegram DPAPI credentials if present in legacy dir and absent in C# store
            var tgCopied = false;
            var tgCopyFailed = false;
            var legacyTgCreds = Path.Combine(srcDir, "telegram", "credentials.json");
            var targetTgCreds = Path.Combine(store.Paths.TelegramDirectory, "credentials.json");
            if (File.Exists(legacyTgCreds) && !File.Exists(targetTgCreds) &&
                !string.Equals(Path.GetFullPath(legacyTgCreds), Path.GetFullPath(targetTgCreds), StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Directory.CreateDirectory(store.Paths.TelegramDirectory);
                    File.Copy(legacyTgCreds, targetTgCreds, overwrite: false);
                    tgCopied = true;
                }
                catch (Exception ex)
                {
                    tgCopyFailed = true;
                    logger?.Warn($"legacy telegram credentials copy failed: {ex.Message}");
                }
            }

            // Only mark migration completed (with CurrentMigrationVersion) when NO eligible login profiles
            // or credential copies failed. If an older v1.2.0 store had a premature true flag and still has
            // unreadable files, reset LegacyPythonMigrated back to false so retries keep running.
            var completed = profilesFailed == 0 && !tgCopyFailed;
            if (markDefaultMigrated)
            {
                store.Mutate(doc =>
                {
                    doc.Preferences.LegacyPythonMigrated = completed;
                    doc.Preferences.LegacyPythonMigrationVersion = completed ? CurrentMigrationVersion : 0;
                    doc.Preferences.LegacyPythonMigrationSource = srcDir;
                });
            }

            var msg = completed
                ? $"Migrated from legacy Python store: {accountsAdded} accounts, {profilesAdded} active profiles, {prevProfilesAdded} previous profiles, {bindingsAdded} bindings, {settingsMigrated} settings."
                : $"Partially migrated from legacy Python store ({profilesFailed} profile(s) unreadable/locked); will retry automatically once accessible.";
            logger?.Info(msg);
            return new LegacyMigrationResult(
                true, completed, srcDir, accountsAdded, snapshotsImported, profilesAdded, prevProfilesAdded,
                profilesSkipped, profilesFailed, bindingsAdded, settingsMigrated, tgCopied, msg);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void QueryRows(IntPtr db, string sql, int colCount, Action<string?[]> onRow)
    {
        var sqlBytes = Encoding.UTF8.GetBytes(sql + "\0");
        var rc = sqlite3_prepare_v2(db, sqlBytes, -1, out var stmt, out _);
        if (rc != SqliteOk || stmt == IntPtr.Zero) return;
        try
        {
            var row = new string?[colCount];
            while (sqlite3_step(stmt) == SqliteRow)
            {
                for (var i = 0; i < colCount; i++)
                {
                    var ptr = sqlite3_column_text(stmt, i);
                    if (ptr == IntPtr.Zero)
                    {
                        row[i] = null;
                    }
                    else
                    {
                        var len = sqlite3_column_bytes(stmt, i);
                        row[i] = len > 0 ? Marshal.PtrToStringUTF8(ptr, len) : "";
                    }
                }
                onRow(row);
            }
        }
        finally
        {
            _ = sqlite3_finalize(stmt);
        }
    }
}
