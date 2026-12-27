using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public sealed record RefreshItemResult(
    string Email,
    string Status,
    bool QuotaReady,
    bool ProfileUpdated,
    string? Error = null,
    string? VerificationUrl = null);

public sealed record RefreshBatchReport(
    List<RefreshItemResult> Results,
    int Updated,
    int Failed,
    int Skipped,
    bool Cancelled,
    string? AbortedReason = null);

public sealed record AccountRemovalResult(
    string Email,
    bool AccountRemoved,
    bool ProfileRemoved,
    int FilesDeleted);

public sealed record StagedRecoveryResult(
    int Restored,
    int Cleaned,
    int Failed);

public sealed partial class ProfileService
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("agytools.managed-profile.v1");

    [GeneratedRegex(@"^\d{8}T\d{6}Z-[0-9a-f]{10}\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyBackupNameRegex();

    [GeneratedRegex(@"^\.deleting-[0-9a-f]{32}-([0-9a-f]{32})\.json\.tmp$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StagedDeleteFileRegex();

    private readonly StateStore _store;
    private readonly IAgyCliService _cli;
    private readonly ICredentialSlot _slot;
    private readonly SafeLogger _logger;

    public ProfileService(StateStore store, IAgyCliService cli, ICredentialSlot slot, SafeLogger logger)
    {
        _store = store;
        _cli = cli;
        _slot = slot;
        _logger = logger;
    }

    public StateStore Store => _store;
    public ICredentialSlot Slot => _slot;

    private string ProfileFilePath(string ident)
    {
        if (ident.Length != 32 || ident.Any(c => !Uri.IsHexDigit(c)))
            throw new DomainException("profile_io", "Invalid managed profile reference.");
        return Path.Combine(_store.Paths.LoginsDirectory, ident.ToLowerInvariant() + ".json");
    }

    public static LoginProfilePayload ReadExternalProfileFile(string path)
    {
        if (!File.Exists(path))
            throw new DomainException("import_unavailable", "Could not read the selected login file.");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > 131072)
            throw new DomainException("backup_format", "Not a restorable AGY login backup.");
        return DecodeManagedBytes(bytes);
    }

    private static string EncodeManagedJson(LoginProfilePayload payload)
    {
        Validation.ValidateProfilePayload(payload);
        // Keep managed login profiles as raw plaintext JSON per user preference (no DPAPI wrapper).
        return JsonSerializer.Serialize(payload, AtomicFiles.JsonIndented) + "\n";
    }

    private static LoginProfilePayload DecodeManagedBytes(byte[] bytes)
    {
        try
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                bytes = bytes[3..];
            var node = JsonNode.Parse(bytes) as JsonObject
                ?? throw new DomainException("backup_format", "Not a restorable AGY login backup.");
            var fmt = node["format"]?.GetValue<string>();
            if (fmt == AppConstants.DpapiProfileFormat)
            {
                var outerEmail = Validation.NormalizeEmail(node["email"]?.GetValue<string>());
                var b64 = node["dpapi"]?.GetValue<string>()
                    ?? throw new DomainException("backup_format", "Invalid DPAPI envelope.");
                var plain = WinDpapi.Unprotect(Convert.FromBase64String(b64), DpapiEntropy);
                var inner = JsonSerializer.Deserialize<LoginProfilePayload>(plain, AtomicFiles.JsonIndented);
                var valid = Validation.ValidateProfilePayload(inner);
                if (!valid.Email.Equals(outerEmail, StringComparison.OrdinalIgnoreCase))
                    throw new DomainException("backup_format", "Managed profile identity mismatch.");
                return valid;
            }
            var plainPayload = JsonSerializer.Deserialize<LoginProfilePayload>(bytes, AtomicFiles.JsonIndented);
            return Validation.ValidateProfilePayload(plainPayload);
        }
        catch (DomainException) { throw; }
        catch
        {
            throw new DomainException("backup_format", "Not a restorable AGY login backup.");
        }
    }

    public (string Ident, LoginProfilePayload Payload) Checkout(string email, bool previous = false)
    {
        var key = Validation.NormalizeEmail(email);
        var doc = _store.ReadSnapshot();
        if (!doc.Profiles.TryGetValue(key, out var entry))
            throw new DomainException("profile_missing", "No matching saved login version.");
        var ident = previous ? entry.Previous : entry.Active;
        if (string.IsNullOrEmpty(ident))
            throw new DomainException("profile_missing", "No matching saved login version.");
        var path = ProfileFilePath(ident);
        if (!File.Exists(path))
        {
            // Self-heal if a previous account removal crashed after staging files to .deleting-*.tmp
            RecoverStagedRemovals();
        }
        if (!File.Exists(path))
            throw new DomainException("profile_io", "Managed login profile file is missing.");
        var payload = DecodeManagedBytes(File.ReadAllBytes(path));
        if (!payload.Email.Equals(key, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("backup_format", "The profile does not belong to the selected account.");
        return (ident, payload);
    }

    public LoginProfilePayload Load(string email, bool previous = false) => Checkout(email, previous).Payload;

    public Dictionary<string, bool> ListProfilesWithPreviousFlag()
    {
        var doc = _store.ReadSnapshot();
        return doc.Profiles.ToDictionary(
            kv => kv.Key,
            kv => !string.IsNullOrEmpty(kv.Value.Previous),
            StringComparer.OrdinalIgnoreCase);
    }

    public static string? ExtractRefreshToken(WindowsCredentialData? cred)
    {
        if (cred is null || string.IsNullOrWhiteSpace(cred.Data)) return null;
        try
        {
            var node = JsonNode.Parse(cred.Data) as JsonObject;
            var rt = node?["token"]?["refresh_token"]?.GetValue<string>()
                  ?? node?["refresh_token"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(rt) ? null : rt;
        }
        catch { return null; }
    }

    public static string? ComputeRefreshTokenHash(WindowsCredentialData? cred)
    {
        var rt = ExtractRefreshToken(cred);
        if (string.IsNullOrEmpty(rt)) return null;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(rt))).ToLowerInvariant();
    }

    public static bool IsSameAccountTokenRenewal(WindowsCredentialData? before, WindowsCredentialData? after)
    {
        if (before is null || after is null) return false;
        if (before.Equals(after)) return true;
        var rtBefore = ExtractRefreshToken(before);
        var rtAfter = ExtractRefreshToken(after);
        return !string.IsNullOrEmpty(rtBefore) && string.Equals(rtBefore, rtAfter, StringComparison.Ordinal);
    }

    private static bool MatchesCredentialOrRenewal(WindowsCredentialData? live, string? expectedFp, string? expectedRtHash)
    {
        if (live is null) return false;
        var liveFp = Validation.ComputeWindowsFingerprint(live);
        if (!string.IsNullOrEmpty(expectedFp) && string.Equals(liveFp, expectedFp, StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrEmpty(expectedRtHash))
        {
            var liveRtHash = ComputeRefreshTokenHash(live);
            if (!string.IsNullOrEmpty(liveRtHash) && string.Equals(liveRtHash, expectedRtHash, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public bool IsProtectedOnDisk(string email, bool previous = false)
    {
        var key = Validation.NormalizeEmail(email);
        var doc = _store.ReadSnapshot();
        if (!doc.Profiles.TryGetValue(key, out var entry)) return false;
        var ident = previous ? entry.Previous : entry.Active;
        if (string.IsNullOrEmpty(ident)) return false;
        var path = ProfileFilePath(ident);
        if (!File.Exists(path)) return false;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            return node?["format"]?.GetValue<string>() == AppConstants.DpapiProfileFormat;
        }
        catch { return false; }
    }

    public int NormalizeStoredProfilesToPlaintext()
    {
        var converted = 0;
        var doc = _store.ReadSnapshot();
        foreach (var (email, entry) in doc.Profiles.ToList())
        {
            foreach (var isPrev in new[] { false, true })
            {
                var ident = isPrev ? entry.Previous : entry.Active;
                if (string.IsNullOrEmpty(ident)) continue;
                var path = ProfileFilePath(ident);
                if (!File.Exists(path) || !IsProtectedOnDisk(email, isPrev)) continue;
                try
                {
                    var payload = DecodeManagedBytes(File.ReadAllBytes(path));
                    var newIdent = Guid.NewGuid().ToString("N");
                    var newPath = ProfileFilePath(newIdent);
                    AtomicFiles.WriteNewText(newPath, EncodeManagedJson(payload));
                    if (!DecodeManagedBytes(File.ReadAllBytes(newPath)).Equals(payload))
                    {
                        File.Delete(newPath);
                        continue;
                    }
                    var swapped = _store.Mutate(d =>
                    {
                        if (!d.Profiles.TryGetValue(email, out var cur)) return false;
                        var currentIdent = isPrev ? cur.Previous : cur.Active;
                        if (currentIdent != ident) return false;
                        if (isPrev) cur.Previous = newIdent; else cur.Active = newIdent;
                        return true;
                    });
                    if (swapped)
                    {
                        try { File.Delete(path); } catch { }
                        converted++;
                    }
                    else
                    {
                        try { File.Delete(newPath); } catch { }
                    }
                }
                catch { }
            }
        }
        return converted;
    }

    public bool SaveProfile(
        LoginProfilePayload payload,
        bool imported = false,
        bool auto = false,
        bool verifySourceSlot = false,
        string? expectedActiveIdent = null,
        bool expectedAbsent = false,
        QueryObservation? observation = null,
        bool overwriteImported = false)
    {
        Validation.ValidateProfilePayload(payload);
        var email = payload.Email;
        if (observation is not null && !observation.Email.Equals(email, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("usage_wrong_account", "The quota does not belong to this profile.");

        void CheckSource()
        {
            if (verifySourceSlot && !payload.Windows.Equals(_slot.Get()))
                throw new DomainException("backup_changed", "The live credential changed before the profile was saved.");
        }

        string? discardIdent = null;
        var written = _store.Mutate(doc =>
        {
            if (auto && (doc.SkipAutoEmails.Contains(email) ||
                         !doc.Accounts.Any(a => a.Email.Equals(email, StringComparison.OrdinalIgnoreCase))))
            {
                return false;
            }
            CheckSource();
            var hasExisting = doc.Profiles.TryGetValue(email, out var row);
            if (expectedAbsent && hasExisting)
                throw new DomainException("profile_changed", "A login was saved while this login task was running; nothing was overwritten.");
            if (expectedActiveIdent is not null)
            {
                if (!hasExisting || row!.Active != expectedActiveIdent)
                    throw new DomainException("profile_changed", "The login profile changed during the query; retry.");
                if (!doc.Accounts.Any(a => a.Email.Equals(email, StringComparison.OrdinalIgnoreCase)))
                    throw new DomainException("account_missing", "The account was removed during the query.");
            }
            if (hasExisting)
            {
                var existingPath = ProfileFilePath(row!.Active);
                if (File.Exists(existingPath) && DecodeManagedBytes(File.ReadAllBytes(existingPath)).Equals(payload))
                {
                    if (imported) RegisterAccountUnsafe(doc, email);
                    if (observation is not null) StateStore.RecordQuotaUnsafe(doc, email, observation.Snapshot);
                    return false;
                }
                if (imported && !overwriteImported)
                    throw new DomainException("profile_exists", "A different profile already exists. The existing login was kept.");
            }

            var newIdent = Guid.NewGuid().ToString("N");
            var newPath = ProfileFilePath(newIdent);
            var encoded = EncodeManagedJson(payload);
            AtomicFiles.WriteNewText(newPath, encoded);
            try
            {
                if (!DecodeManagedBytes(File.ReadAllBytes(newPath)).Equals(payload))
                    throw new DomainException("profile_io", "The protected profile did not pass readback.");
                CheckSource();
                discardIdent = hasExisting ? row!.Previous : null;
                doc.Profiles[email] = new ProfileIndexEntry
                {
                    Email = email,
                    Active = newIdent,
                    Previous = hasExisting ? row!.Active : null,
                };
                if (!auto && expectedActiveIdent is null) RegisterAccountUnsafe(doc, email);
                if (observation is not null) StateStore.RecordQuotaUnsafe(doc, email, observation.Snapshot);
                return true;
            }
            catch
            {
                try { File.Delete(newPath); } catch { }
                throw;
            }
        });

        if (!string.IsNullOrEmpty(discardIdent))
        {
            try { File.Delete(ProfileFilePath(discardIdent)); } catch { }
        }
        return written;
    }

    private static void RegisterAccountUnsafe(StoreDocument doc, string email)
    {
        doc.SkipAutoEmails.Remove(email);
        doc.RemovedEmails.Remove(email);
        if (!doc.Accounts.Any(a => a.Email.Equals(email, StringComparison.OrdinalIgnoreCase)))
        {
            doc.Accounts.Add(new AccountEntry
            {
                Email = email,
                Alias = Validation.DefaultAliasForEmail(email),
                FirstSeen = StateStore.NowStamp(),
            });
        }
    }

    public void ExportProfile(string email, string targetPath, bool previous = false)
    {
        var payload = Load(email, previous);
        var json = JsonSerializer.Serialize(payload, AtomicFiles.JsonIndented) + "\n";
        AtomicFiles.WriteNewText(targetPath, json);
    }

    public (bool AddedActive, bool AddedPrevious) ImportLegacyProfilePair(
        string email, LoginProfilePayload? previous, LoginProfilePayload active)
    {
        var key = Validation.NormalizeEmail(email);
        Validation.ValidateProfilePayload(active);
        if (previous is not null) Validation.ValidateProfilePayload(previous);
        if (_store.ReadSnapshot().Profiles.ContainsKey(key)) return (false, false);

        string? prevIdent = null;
        string? prevPath = null;
        var activeIdent = Guid.NewGuid().ToString("N");
        var activePath = ProfileFilePath(activeIdent);
        try
        {
            if (previous is not null && !previous.Equals(active))
            {
                prevIdent = Guid.NewGuid().ToString("N");
                prevPath = ProfileFilePath(prevIdent);
                AtomicFiles.WriteNewText(prevPath, EncodeManagedJson(previous));
            }
            AtomicFiles.WriteNewText(activePath, EncodeManagedJson(active));

            var inserted = _store.Mutate(doc =>
            {
                if (doc.RemovedEmails.Contains(key) || doc.SkipAutoEmails.Contains(key)) return false;
                if (doc.Profiles.ContainsKey(key)) return false;
                doc.Profiles[key] = new ProfileIndexEntry
                {
                    Email = key,
                    Active = activeIdent,
                    Previous = prevIdent,
                };
                RegisterAccountUnsafe(doc, key);
                return true;
            });
            if (!inserted)
            {
                try { File.Delete(activePath); } catch { }
                if (prevPath is not null) try { File.Delete(prevPath); } catch { }
                return (false, false);
            }
            return (true, prevIdent is not null);
        }
        catch
        {
            try { if (File.Exists(activePath)) File.Delete(activePath); } catch { }
            if (prevPath is not null) try { if (File.Exists(prevPath)) File.Delete(prevPath); } catch { }
            throw;
        }
    }

    public bool BackfillLegacyPreviousProfile(string email, LoginProfilePayload previous)
    {
        var key = Validation.NormalizeEmail(email);
        Validation.ValidateProfilePayload(previous);
        if (!previous.Email.Equals(key, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("backup_format", "The profile does not belong to the selected account.");

        var snap = _store.ReadSnapshot();
        if (snap.RemovedEmails.Contains(key) || snap.SkipAutoEmails.Contains(key))
            return false;
        if (!snap.Profiles.TryGetValue(key, out var existing) || !string.IsNullOrEmpty(existing.Previous))
            return false;

        if (!string.IsNullOrEmpty(existing.Active))
        {
            var activePath = ProfileFilePath(existing.Active);
            if (File.Exists(activePath))
            {
                try
                {
                    if (DecodeManagedBytes(File.ReadAllBytes(activePath)).Equals(previous))
                        return false;
                }
                catch { }
            }
        }

        var prevIdent = Guid.NewGuid().ToString("N");
        var prevPath = ProfileFilePath(prevIdent);
        try
        {
            AtomicFiles.WriteNewText(prevPath, EncodeManagedJson(previous));
            var updated = _store.Mutate(doc =>
            {
                if (doc.RemovedEmails.Contains(key) || doc.SkipAutoEmails.Contains(key)) return false;
                if (!doc.Profiles.TryGetValue(key, out var cur) || !string.IsNullOrEmpty(cur.Previous)) return false;
                cur.Previous = prevIdent;
                return true;
            });
            if (!updated)
            {
                try { File.Delete(prevPath); } catch { }
                return false;
            }
            return true;
        }
        catch
        {
            try { if (File.Exists(prevPath)) File.Delete(prevPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Recovers or cleans up `.deleting-&lt;tx&gt;-&lt;ident&gt;.json.tmp` files left behind when a previous
    /// RemoveAccountComplete process crashed mid-operation.
    /// - If state.json still references &lt;ident&gt; (crash before commit): restores &lt;ident&gt;.json.
    /// - If state.json no longer references &lt;ident&gt; (crash after commit): deletes the orphaned temp file.
    /// </summary>
    public StagedRecoveryResult RecoverStagedRemovals()
    {
        var dir = _store.Paths.LoginsDirectory;
        if (!Directory.Exists(dir)) return new StagedRecoveryResult(0, 0, 0);
        if (!Directory.EnumerateFiles(dir, ".deleting-*.tmp").Any())
            return new StagedRecoveryResult(0, 0, 0);

        using var _ = new FileMutexLock(_store.Paths.LoginsLockFile);
        return RecoverStagedRemovalsLocked();
    }

    private StagedRecoveryResult RecoverStagedRemovalsLocked()
    {
        var dir = _store.Paths.LoginsDirectory;
        if (!Directory.Exists(dir)) return new StagedRecoveryResult(0, 0, 0);

        var stagedFiles = Directory.EnumerateFiles(dir, ".deleting-*.tmp")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ThenBy(p => p, StringComparer.Ordinal)
            .ToList();
        if (stagedFiles.Count == 0) return new StagedRecoveryResult(0, 0, 0);

        var snap = _store.ReadSnapshot();
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in snap.Profiles.Values)
        {
            if (!string.IsNullOrEmpty(entry.Active)) referenced.Add(entry.Active);
            if (!string.IsNullOrEmpty(entry.Previous)) referenced.Add(entry.Previous);
        }

        var restored = 0;
        var cleaned = 0;
        var failed = 0;
        foreach (var stagedPath in stagedFiles)
        {
            var match = StagedDeleteFileRegex().Match(Path.GetFileName(stagedPath));
            if (!match.Success) continue;
            var ident = match.Groups[1].Value.ToLowerInvariant();
            var originalPath = ProfileFilePath(ident);
            try
            {
                if (referenced.Contains(ident))
                {
                    if (!File.Exists(originalPath))
                    {
                        File.Move(stagedPath, originalPath);
                        restored++;
                        _logger.Info($"recovered staged login profile after interrupted removal: {ident}.json");
                    }
                    else
                    {
                        File.Delete(stagedPath);
                        cleaned++;
                        _logger.Info($"cleaned redundant staged login file: {Path.GetFileName(stagedPath)}");
                    }
                }
                else
                {
                    File.Delete(stagedPath);
                    cleaned++;
                    _logger.Info($"cleaned committed staged login file: {Path.GetFileName(stagedPath)}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
                _logger.Warn($"staged login recovery deferred for {Path.GetFileName(stagedPath)}: {ex.Message}");
            }
        }
        return new StagedRecoveryResult(restored, cleaned, failed);
    }

    private List<string> FindRemainingStagedFilesForIdents(HashSet<string> targetIdents)
    {
        var matches = new List<string>();
        var dir = _store.Paths.LoginsDirectory;
        if (targetIdents.Count == 0 || !Directory.Exists(dir)) return matches;
        foreach (var stagedPath in Directory.EnumerateFiles(dir, ".deleting-*.tmp"))
        {
            var match = StagedDeleteFileRegex().Match(Path.GetFileName(stagedPath));
            if (match.Success && targetIdents.Contains(match.Groups[1].Value))
                matches.Add(stagedPath);
        }
        return matches;
    }

    public AccountRemovalResult RemoveAccountComplete(string email)
    {
        var key = Validation.NormalizeEmail(email);
        using var _ = new FileMutexLock(_store.Paths.LoginsLockFile);
        RecoverStagedRemovalsLocked();

        var snap = _store.ReadSnapshot();
        var hasAccount = snap.Accounts.Any(a => a.Email.Equals(key, StringComparison.OrdinalIgnoreCase));
        var hasProfile = snap.Profiles.TryGetValue(key, out var profEntry);
        if (!hasAccount && !hasProfile)
            throw new DomainException("account_missing", "This account is not recorded.");

        var targetIdents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filesToDelete = new List<string>();
        if (hasProfile && profEntry is not null)
        {
            foreach (var ident in new[] { profEntry.Active, profEntry.Previous })
            {
                if (!string.IsNullOrEmpty(ident))
                {
                    targetIdents.Add(ident);
                    filesToDelete.Add(ProfileFilePath(ident));
                }
            }
        }

        // If any staged deletion file for this account is still present after RecoverStagedRemovalsLocked()
        // (e.g. still locked by another process), fail honestly BEFORE mutating state.json so removal never
        // reports success while leaving plaintext credentials on disk.
        var blockingStaged = FindRemainingStagedFilesForIdents(targetIdents);
        if (blockingStaged.Count > 0)
        {
            throw new DomainException(
                "profile_io",
                $"Could not delete staged managed login file '{Path.GetFileName(blockingStaged[0])}' because it is still in use or inaccessible.");
        }

        // Transactional staged removal: rename files inside logins/ first so any lock/permission failure
        // rolls back every already-staged file and leaves the account + active login 100% intact.
        var staged = new List<(string OriginalPath, string StagedPath)>();
        void RollbackStaged()
        {
            for (var i = staged.Count - 1; i >= 0; i--)
            {
                var (orig, tmp) = staged[i];
                try
                {
                    if (File.Exists(tmp) && !File.Exists(orig))
                        File.Move(tmp, orig);
                }
                catch { }
            }
        }

        foreach (var path in filesToDelete.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path)) continue;
            var stagedPath = Path.Combine(
                Path.GetDirectoryName(path)!,
                $".deleting-{Guid.NewGuid():N}-{Path.GetFileName(path)}.tmp");
            try
            {
                File.Move(path, stagedPath);
                staged.Add((path, stagedPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RollbackStaged();
                throw new DomainException("profile_io", $"Could not delete managed login file '{Path.GetFileName(path)}': {ex.Message}", ex);
            }
        }

        (bool AccRemoved, bool ProfRemoved) removed;
        try
        {
            removed = _store.Mutate(doc =>
            {
                var idx = doc.Accounts.FindIndex(a => a.Email.Equals(key, StringComparison.OrdinalIgnoreCase));
                var aRem = idx >= 0;
                if (aRem) doc.Accounts.RemoveAt(idx);
                doc.RemovedEmails.Add(key);
                var pRem = doc.Profiles.Remove(key);
                doc.SkipAutoEmails.Add(key);
                return (aRem, pRem);
            });
        }
        catch
        {
            RollbackStaged();
            throw;
        }

        // State committed cleanly; now permanently delete the staged temp files.
        var deletedCount = 0;
        foreach (var (_, stagedPath) in staged)
        {
            try
            {
                if (File.Exists(stagedPath)) File.Delete(stagedPath);
                deletedCount++;
            }
            catch (Exception ex)
            {
                _logger.Warn($"staged login cleanup deferred: {ex.Message}");
            }
        }

        _logger.Info($"removed account {key}: account={removed.AccRemoved}, profile={removed.ProfRemoved}, files_deleted={deletedCount}");
        return new AccountRemovalResult(key, removed.AccRemoved, removed.ProfRemoved, deletedCount);
    }

    public void ForgetProfile(string email)
    {
        var key = Validation.NormalizeEmail(email);
        ProfileIndexEntry? removed = null;
        _store.Mutate(doc =>
        {
            if (doc.Profiles.Remove(key, out var entry)) removed = entry;
            doc.SkipAutoEmails.Add(key);
        });
        if (removed is not null)
        {
            foreach (var ident in new[] { removed.Active, removed.Previous })
            {
                if (!string.IsNullOrEmpty(ident))
                {
                    try { File.Delete(ProfileFilePath(ident)); } catch { }
                }
            }
        }
    }

    public (Dictionary<string, LoginProfilePayload> Candidates, int Unreadable) ScanLegacyBackups(string? directory = null)
    {
        var dir = directory ?? _store.Paths.BackupsDirectory;
        var candidates = new Dictionary<string, LoginProfilePayload>(StringComparer.OrdinalIgnoreCase);
        var unreadable = 0;
        if (!Directory.Exists(dir)) return (candidates, 0);
        foreach (var path in Directory.EnumerateFiles(dir, "*.json").OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            if (!LegacyBackupNameRegex().IsMatch(Path.GetFileName(path))) continue;
            try
            {
                var doc = ReadExternalProfileFile(path);
                candidates.TryAdd(doc.Email, doc);
            }
            catch { unreadable++; }
        }
        return (candidates, unreadable);
    }

    public async Task<(QueryObservation Observation, LoginProfilePayload Payload)> CaptureCurrentAsync(
        string? expectedEmail = null, string? selectedCli = null, CancellationToken cancellationToken = default, bool verifyIdentityOnly = false)
    {
        var before = _slot.Get() ?? throw new DomainException("backup_empty", "No saved AGY login.");
        var cliPath = selectedCli ?? _store.ReadSnapshot().Preferences.SelectedCliPath;
        var obs = verifyIdentityOnly
            ? await _cli.VerifyDefaultIdentityAsync(cliPath, _store, cancellationToken)
            : await _cli.QueryDefaultAsync(cliPath, _store, cancellationToken);
        var email = Validation.NormalizeEmail(obs.Email);
        if (!string.IsNullOrWhiteSpace(expectedEmail) &&
            !email.Equals(Validation.NormalizeEmail(expectedEmail), StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException("backup_wrong_account", "The current account differs from the requested account.");
        }
        var after = _slot.Get();
        if (after is null || (!before.Equals(after) && !IsSameAccountTokenRenewal(before, after)))
            throw new DomainException("backup_changed", "The AGY credential changed during identity verification.");
        var payload = Validation.ValidateProfilePayload(new LoginProfilePayload
        {
            Format = AppConstants.WindowsLoginFormat,
            Email = email,
            Windows = after,
        });
        return (obs, payload);
    }

    public async Task<QueryObservation> RefreshOneAsync(
        string email, QueryInterval? interval = null, string? selectedCli = null,
        Action<double>? onWait = null, Action? onStart = null, CancellationToken cancellationToken = default)
    {
        var key = Validation.NormalizeEmail(email);
        var (ident, payload) = Checkout(key);
        var cliPath = selectedCli ?? _store.ReadSnapshot().Preferences.SelectedCliPath;
        (QueryObservation obs, LoginProfilePayload renewed) = interval is null
            ? await _cli.QueryProfileAsync(payload, cliPath, _store, cancellationToken)
            : await interval.RunAsync(ct =>
            {
                onStart?.Invoke();
                return _cli.QueryProfileAsync(payload, cliPath, _store, ct);
            }, onWait, cancellationToken);

        if (!obs.Email.Equals(key, StringComparison.OrdinalIgnoreCase) ||
            !renewed.Email.Equals(key, StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException("usage_wrong_account", "The CLI returned a different account; nothing was saved.");
        }
        var updated = SaveProfile(renewed, expectedActiveIdent: ident, observation: obs);
        obs.ProfileUpdated = updated;
        return obs;
    }

    public async Task<RefreshBatchReport> RefreshManyAsync(
        IEnumerable<string> emails, QueryInterval? interval = null, string? selectedCli = null,
        Action<RefreshItemResult>? onResult = null, Action<string, double>? onWait = null,
        Action<string>? onStart = null, CancellationToken cancellationToken = default)
    {
        var results = new List<RefreshItemResult>();
        var cancelled = false;
        string? abortedReason = null;
        var limiter = interval ?? new QueryInterval(_store);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawEmail in emails)
        {
            var email = rawEmail.Trim().ToLowerInvariant();
            if (!seen.Add(email)) continue;
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            RefreshItemResult item;
            try
            {
                var obs = await RefreshOneAsync(
                    email, limiter, selectedCli,
                    waitSec => onWait?.Invoke(email, waitSec),
                    () => onStart?.Invoke(email),
                    cancellationToken);
                item = new RefreshItemResult(
                    email,
                    obs.QuotaReady ? "updated" : "error",
                    obs.QuotaReady,
                    obs.ProfileUpdated == true,
                    obs.QuotaReady ? null : obs.QuotaError ?? "usage_failed",
                    obs.QuotaReady ? null : obs.VerificationUrl);
            }
            catch (DomainException ex) when (ex.Code == "usage_cancelled")
            {
                cancelled = true;
                break;
            }
            catch (DomainException ex)
            {
                item = new RefreshItemResult(
                    email,
                    ex.Code == "profile_missing" ? "skipped" : "error",
                    false, false, ex.Code);
            }
            catch (IOException)
            {
                item = new RefreshItemResult(email, "error", false, false, "profile_io");
            }

            results.Add(item with { VerificationUrl = null });
            onResult?.Invoke(item);

            // Circuit-breaker: stop hammering remaining accounts on request rate-limit or network outage.
            if (item.Error is "usage_rate_limited" or "usage_network")
            {
                abortedReason = item.Error;
                break;
            }
        }

        return new RefreshBatchReport(
            results,
            results.Count(r => r.Status == "updated"),
            results.Count(r => r.Status == "error"),
            results.Count(r => r.Status == "skipped"),
            cancelled,
            abortedReason);
    }

    public RecoveryNotice? InspectRecovery(bool checkLiveSlot = false)
    {
        var dir = _store.Paths.RecoveryDirectory;
        if (!Directory.Exists(dir)) return null;
        var marker = Directory.EnumerateFiles(dir, "switch-*.json").OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault();
        if (marker is null) return null;
        var txId = Path.GetFileNameWithoutExtension(marker);
        RecoveryMarkerDoc? tx;
        try
        {
            tx = JsonSerializer.Deserialize<RecoveryMarkerDoc>(File.ReadAllText(marker), AtomicFiles.JsonIndented);
            if (tx is null) throw new InvalidDataException();
        }
        catch
        {
            return new RecoveryNotice
            {
                Id = txId,
                MarkerPath = marker,
                TargetEmail = "未知目标",
                State = "severe",
                Message = "发现损坏的切换恢复事务记录，请确认当前登录状态后解除锁定。",
            };
        }

        var backupPath = string.IsNullOrEmpty(tx.BackupFile) ? null : Path.Combine(dir, tx.BackupFile);
        var canRestore = false;
        if (tx.PreviousPresent && backupPath is not null && File.Exists(backupPath))
        {
            try
            {
                var prev = DecodeManagedBytes(File.ReadAllBytes(backupPath));
                canRestore = Validation.ComputeWindowsFingerprint(prev.Windows) == tx.PreviousFingerprint;
            }
            catch { canRestore = false; }
        }

        var state = "pending";
        var msg = $"上次切换（{tx.PreviousEmail ?? "空槽"} → {tx.TargetEmail}）未确认完成，后续切换已锁定。";
        if (checkLiveSlot)
        {
            try
            {
                var current = _slot.Get();
                var fp = Validation.ComputeWindowsFingerprint(current);
                if (fp == tx.TargetFingerprint)
                    msg = $"当前系统凭据与上次切换目标（{tx.TargetEmail}）一致，可确认并解除锁定。";
                else if (MatchesCredentialOrRenewal(current, tx.TargetFingerprint, tx.TargetRefreshTokenHash))
                    msg = $"当前系统凭据属于上次切换目标（{tx.TargetEmail}，含令牌续期），可恢复切换前账号或解除锁定。";
                else if (tx.PreviousPresent && fp == tx.PreviousFingerprint)
                    msg = $"当前系统凭据仍是切换前账号（{tx.PreviousEmail}），可确认并解除锁定。";
                else if (tx.PreviousPresent && MatchesCredentialOrRenewal(current, tx.PreviousFingerprint, tx.PreviousRefreshTokenHash))
                    msg = $"当前系统凭据属于切换前账号（{tx.PreviousEmail}，含令牌续期），可确认并解除锁定。";
                else if (!tx.PreviousPresent && current is null)
                    msg = "当前系统凭据仍为空，可确认并解除锁定。";
                else
                {
                    state = "severe";
                    msg = "当前系统凭据与切换前后快照均不一致，未自动覆盖；请核对后恢复或解除锁定。";
                }
            }
            catch { state = "severe"; }
        }

        return new RecoveryNotice
        {
            Id = string.IsNullOrEmpty(tx.Id) ? txId : tx.Id,
            MarkerPath = marker,
            BackupPath = backupPath is not null && File.Exists(backupPath) ? backupPath : null,
            PreviousEmail = tx.PreviousEmail,
            TargetEmail = tx.TargetEmail,
            PreviousPresent = tx.PreviousPresent,
            PreviousFingerprint = tx.PreviousFingerprint,
            PreviousRefreshTokenHash = tx.PreviousRefreshTokenHash,
            TargetFingerprint = tx.TargetFingerprint,
            TargetRefreshTokenHash = tx.TargetRefreshTokenHash,
            CreatedAt = tx.CreatedAt,
            CanRestore = canRestore,
            State = state,
            Message = msg,
        };
    }

    private void ArchiveRecoveryFiles(string txId, string? markerPath, string? backupPath)
    {
        var dest = Path.Combine(_store.Paths.RecoveryDirectory, "abandoned", txId);
        Directory.CreateDirectory(dest);
        foreach (var src in new[] { backupPath, markerPath })
        {
            if (!string.IsNullOrEmpty(src) && File.Exists(src))
                File.Move(src, Path.Combine(dest, Path.GetFileName(src)), overwrite: true);
        }
    }

    public void AbandonRecovery(string txId)
    {
        using var _ = new FileMutexLock(_store.Paths.WriterLockFile, TimeSpan.Zero, "profile_busy", "Another AgyTools login change is in progress.");
        var notice = InspectRecovery();
        if (notice is null || notice.Id != txId)
            throw new DomainException("recovery_missing", "The recovery transaction is no longer active.");
        ArchiveRecoveryFiles(txId, notice.MarkerPath, notice.BackupPath);
        _logger.Info($"abandoned recovery transaction {txId}");
    }

    public async Task<QueryObservation> RestoreRecoveryAsync(string txId, string? selectedCli = null, CancellationToken cancellationToken = default)
    {
        using var _ = new FileMutexLock(_store.Paths.WriterLockFile, TimeSpan.Zero, "profile_busy", "Another AgyTools login change is in progress.");
        var notice = InspectRecovery(checkLiveSlot: true);
        if (notice is null || notice.Id != txId)
            throw new DomainException("recovery_missing", "The recovery transaction is no longer active.");
        if (!notice.CanRestore || string.IsNullOrEmpty(notice.BackupPath))
            throw new DomainException("recovery_unavailable", "No verified pre-switch backup is available to restore.");

        var prev = DecodeManagedBytes(File.ReadAllBytes(notice.BackupPath));
        if (Validation.ComputeWindowsFingerprint(prev.Windows) != notice.PreviousFingerprint)
            throw new DomainException("backup_format", "Pre-switch backup fingerprint mismatch.");
        var current = _slot.Get();
        var matchesTarget = MatchesCredentialOrRenewal(current, notice.TargetFingerprint, notice.TargetRefreshTokenHash);
        var matchesPrevious = MatchesCredentialOrRenewal(current, notice.PreviousFingerprint, notice.PreviousRefreshTokenHash);
        if (current is not null && !matchesTarget && !matchesPrevious)
            throw new DomainException("backup_changed", "The system login was changed by another process; refusing to overwrite.");

        _slot.Put(prev.Windows);
        if (!prev.Windows.Equals(_slot.Get()))
            throw new DomainException("backup_changed", "System credential readback mismatch during recovery.");
        var cliPath = selectedCli ?? _store.ReadSnapshot().Preferences.SelectedCliPath;
        var obs = await _cli.VerifyDefaultIdentityAsync(cliPath, _store, cancellationToken);
        if (!obs.Email.Equals(prev.Email, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("switch_unverified", "Restored credential did not verify as the previous account.");

        // If AGY renewed access_token of the restored previous account during verification, persist it cleanly.
        var afterRestore = _slot.Get();
        if (afterRestore is not null && !prev.Windows.Equals(afterRestore) && IsSameAccountTokenRenewal(prev.Windows, afterRestore))
        {
            try
            {
                SaveProfile(new LoginProfilePayload { Format = AppConstants.WindowsLoginFormat, Email = prev.Email, Windows = afterRestore },
                    verifySourceSlot: true);
            }
            catch { }
        }

        ArchiveRecoveryFiles(txId, notice.MarkerPath, notice.BackupPath);
        _store.RecordDefaultObservation(obs);
        _store.Mutate(doc => doc.Preferences.IntendedEmail = prev.Email);
        _logger.Info($"restored pre-switch account {prev.Email} from transaction {txId}");
        return obs;
    }

    /// <summary>
    /// Crash-safe, identity-verified credential switch (modeled on CodexTools CredentialSwitch).
    /// expectedSourceEmail=null authorizes ONLY an empty Windows slot.
    /// </summary>
    public async Task<QueryObservation> SwitchAsync(
        string targetEmail, string? expectedSourceEmail, string? selectedCli = null, CancellationToken cancellationToken = default)
    {
        var target = Validation.NormalizeEmail(targetEmail);
        var expected = string.IsNullOrWhiteSpace(expectedSourceEmail) ? null : Validation.NormalizeEmail(expectedSourceEmail);
        var cliPath = selectedCli ?? _store.ReadSnapshot().Preferences.SelectedCliPath;

        using var _ = new FileMutexLock(_store.Paths.WriterLockFile, TimeSpan.Zero, "profile_busy", "Another AgyTools login change is in progress.");
        if (InspectRecovery() is not null)
            throw new DomainException("switch_recovery_pending", "An unresolved credential switch recovery is pending.");

        var desired = Load(target).Windows;
        var source = _slot.Get();
        if ((source is null) != (expected is null))
            throw new DomainException("switch_source", "The source login is not in the confirmed state.");

        if (source is not null)
        {
            var (obsBefore, original) = await CaptureCurrentAsync(expected, cliPath, cancellationToken, verifyIdentityOnly: true);
            if (!source.Equals(original.Windows) && !IsSameAccountTokenRenewal(source, original.Windows))
                throw new DomainException("backup_changed", "The original login changed.");
            source = original.Windows;
            SaveProfile(original, verifySourceSlot: true);
            if (expected!.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                _store.Mutate(doc => doc.Preferences.IntendedEmail = target);
                return obsBefore;
            }
        }

        if ((source is null && _slot.Get() is not null) || (source is not null && !source.Equals(_slot.Get())))
            throw new DomainException("backup_changed", "The source changed before the switch. Nothing was written.");

        var targetFp = Validation.ComputeWindowsFingerprint(desired)!;
        var targetRtHash = ComputeRefreshTokenHash(desired);
        var sourceFp = Validation.ComputeWindowsFingerprint(source);
        var sourceRtHash = ComputeRefreshTokenHash(source);

        var txId = $"switch-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..31];
        Directory.CreateDirectory(_store.Paths.RecoveryDirectory);
        var markerPath = Path.Combine(_store.Paths.RecoveryDirectory, txId + ".json");
        string? backupName = source is not null ? txId + ".backup" : null;
        string? backupPath = backupName is not null ? Path.Combine(_store.Paths.RecoveryDirectory, backupName) : null;
        if (source is not null && backupPath is not null)
        {
            var backupPayload = new LoginProfilePayload { Format = AppConstants.WindowsLoginFormat, Email = expected!, Windows = source };
            AtomicFiles.WriteTextAtomic(backupPath, EncodeManagedJson(backupPayload));
        }
        AtomicFiles.WriteJsonAtomic(markerPath, new RecoveryMarkerDoc
        {
            Version = 1,
            Id = txId,
            PreviousEmail = expected,
            TargetEmail = target,
            PreviousPresent = source is not null,
            PreviousFingerprint = sourceFp,
            PreviousRefreshTokenHash = sourceRtHash,
            TargetFingerprint = targetFp,
            TargetRefreshTokenHash = targetRtHash,
            BackupFile = backupName,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
        });

        void FinalizeRecovery()
        {
            try { if (File.Exists(markerPath)) File.Delete(markerPath); } catch { }
            try { if (backupPath is not null && File.Exists(backupPath)) File.Delete(backupPath); } catch { }
        }

        _slot.Put(desired);
        QueryObservation obs;
        try
        {
            if (!desired.Equals(_slot.Get()))
                throw new DomainException("backup_changed", "The system login was changed concurrently.");
            obs = await _cli.VerifyDefaultIdentityAsync(cliPath, _store, cancellationToken);
            if (!obs.Email.Equals(target, StringComparison.OrdinalIgnoreCase))
                throw new DomainException("switch_identity", "The new CLI returned a different identity.");
        }
        catch (Exception ex) when (ex is DomainException or IOException)
        {
            var liveAfterFail = _slot.Get();
            var liveStillTarget = MatchesCredentialOrRenewal(liveAfterFail, targetFp, targetRtHash);
            if (source is null && liveAfterFail is not null && liveStillTarget && _slot.ClearIfUnchanged(liveAfterFail))
            {
                FinalizeRecovery();
                throw new DomainException("switch_empty_restored", "Target verification failed; the slot is empty again.", ex);
            }
            if (source is not null && liveStillTarget)
            {
                _slot.Put(source);
                var restored = false;
                try
                {
                    var check = await _cli.VerifyDefaultIdentityAsync(cliPath, _store, CancellationToken.None);
                    restored = check.Email.Equals(expected, StringComparison.OrdinalIgnoreCase);
                }
                catch { restored = false; }
                if (restored)
                {
                    FinalizeRecovery();
                    throw new DomainException("switch_reverted", "Target verification failed; original identity reverified.", ex);
                }
            }
            // Keep durable recovery marker + backup intact for user action!
            throw new DomainException("switch_unverified", "Target not verified. No further login was overwritten.", ex);
        }

        // Handle official access-token renewal during verification safely without an unnecessary extra CLI call.
        var liveAfterOk = _slot.Get();
        if (!desired.Equals(liveAfterOk))
        {
            if (liveAfterOk is not null && IsSameAccountTokenRenewal(desired, liveAfterOk))
            {
                try
                {
                    var renewedPayload = Validation.ValidateProfilePayload(new LoginProfilePayload
                    {
                        Format = AppConstants.WindowsLoginFormat,
                        Email = target,
                        Windows = liveAfterOk,
                    });
                    SaveProfile(renewedPayload, verifySourceSlot: true);
                }
                catch (Exception ex) when (ex is DomainException or IOException)
                {
                    throw new DomainException("switch_unverified", "The login changed during renewal; refresh before retrying.", ex);
                }
            }
            else
            {
                throw new DomainException("switch_unverified", "The system login changed concurrently during verification.", null);
            }
        }

        FinalizeRecovery();
        _store.RecordDefaultObservation(obs);
        _store.Mutate(doc => doc.Preferences.IntendedEmail = target);
        _logger.Info($"switched default account from {expected ?? "empty"} to {target}; quota_ready={obs.QuotaReady}");
        return obs;
    }

    private sealed class RecoveryMarkerDoc
    {
        public int Version { get; set; } = 1;
        public string Id { get; set; } = string.Empty;
        public string? PreviousEmail { get; set; }
        public string TargetEmail { get; set; } = string.Empty;
        public bool PreviousPresent { get; set; }
        public string? PreviousFingerprint { get; set; }
        public string? PreviousRefreshTokenHash { get; set; }
        public string TargetFingerprint { get; set; } = string.Empty;
        public string? TargetRefreshTokenHash { get; set; }
        public string? BackupFile { get; set; }
        public string? CreatedAt { get; set; }
    }
}
