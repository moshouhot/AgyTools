using System.Text.Json;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

/// <summary>
/// Cross-process locked, atomic JSON persistence for accounts, profile index,
/// preferences, bindings, and verified CLI version cache.
/// </summary>
public sealed class StateStore
{
    public AppPaths Paths { get; }

    public StateStore(AppPaths paths)
    {
        Paths = paths;
        Paths.EnsureDirectories();
    }

    public StoreDocument ReadSnapshot()
    {
        using var _ = new FileMutexLock(Paths.StateLockFile);
        return ReadUnsafe();
    }

    public T Mutate<T>(Func<StoreDocument, T> action)
    {
        using var _ = new FileMutexLock(Paths.StateLockFile);
        var doc = ReadUnsafe();
        var result = action(doc);
        WriteUnsafe(doc);
        return result;
    }

    public void Mutate(Action<StoreDocument> action)
    {
        Mutate(doc =>
        {
            action(doc);
            return 0;
        });
    }

    private StoreDocument ReadUnsafe()
    {
        if (!File.Exists(Paths.StateFile)) return new StoreDocument();
        try
        {
            var raw = File.ReadAllText(Paths.StateFile);
            var doc = JsonSerializer.Deserialize<StoreDocument>(raw, AtomicFiles.JsonIndented) ?? new StoreDocument();
            doc.Accounts ??= [];
            doc.Profiles ??= new(StringComparer.OrdinalIgnoreCase);
            doc.RemovedEmails ??= new(StringComparer.OrdinalIgnoreCase);
            doc.SkipAutoEmails ??= new(StringComparer.OrdinalIgnoreCase);
            doc.Bindings ??= [];
            doc.VerifiedVersions ??= new(StringComparer.Ordinal);
            doc.Preferences ??= new();
            return doc;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new DomainException("state_unavailable", "Could not read local AgyTools state.", ex);
        }
    }

    private void WriteUnsafe(StoreDocument doc)
    {
        try
        {
            AtomicFiles.WriteJsonAtomic(Paths.StateFile, doc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DomainException("state_unavailable", "Could not persist local AgyTools state.", ex);
        }
    }

    public static string NowStamp() => DateTimeOffset.UtcNow.ToString("O");

    public List<AccountEntry> ListAccounts() => SortAccountsUnsafe(ReadSnapshot().Accounts);

    private static List<AccountEntry> SortAccountsUnsafe(IEnumerable<AccountEntry> accounts) =>
        accounts
            .OrderBy(a => a.SortOrder.HasValue ? 0 : 1)
            .ThenBy(a => a.SortOrder ?? int.MaxValue)
            .ThenBy(a => a.FirstSeen, StringComparer.Ordinal)
            .ThenBy(a => a.Email, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static List<string> ComputeMovedOrder(IReadOnlyList<string> currentOrder, string sourceEmail, string targetEmail)
    {
        var list = currentOrder
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count <= 1 || string.IsNullOrWhiteSpace(sourceEmail) || string.IsNullOrWhiteSpace(targetEmail))
            return list;

        var src = sourceEmail.Trim().ToLowerInvariant();
        var dst = targetEmail.Trim().ToLowerInvariant();
        if (src.Equals(dst, StringComparison.OrdinalIgnoreCase))
            return list;

        var srcIdx = list.FindIndex(e => e.Equals(src, StringComparison.OrdinalIgnoreCase));
        var dstIdx = list.FindIndex(e => e.Equals(dst, StringComparison.OrdinalIgnoreCase));
        if (srcIdx < 0 || dstIdx < 0 || srcIdx == dstIdx)
            return list;

        var item = list[srcIdx];
        list.RemoveAt(srcIdx);
        list.Insert(dstIdx, item);
        return list;
    }

    /// <summary>
    /// Applies a reordered visible subset back into the full account order, keeping
    /// all non-visible accounts at their original slots.
    /// </summary>
    public static List<string> MergeVisibleOrder(IReadOnlyList<string> fullOrder, IReadOnlyList<string> reorderedVisible)
    {
        var full = fullOrder
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var visible = reorderedVisible
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(e => full.Contains(e, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (visible.Count <= 1) return full;

        var visibleSet = new HashSet<string>(visible, StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(full.Count);
        var nextVisible = 0;
        foreach (var email in full)
        {
            if (visibleSet.Contains(email))
                result.Add(visible[nextVisible++]);
            else
                result.Add(email);
        }
        return result;
    }

    public List<string> ReorderAccounts(IReadOnlyList<string> orderedEmails, bool switchToFixedOrder = false)
    {
        return Mutate(doc =>
        {
            var currentSorted = SortAccountsUnsafe(doc.Accounts);
            if (currentSorted.Count == 0) return new List<string>();

            var byEmail = currentSorted.ToDictionary(a => a.Email, StringComparer.OrdinalIgnoreCase);
            var finalList = new List<AccountEntry>(currentSorted.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in orderedEmails)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var key = raw.Trim().ToLowerInvariant();
                if (seen.Add(key) && byEmail.TryGetValue(key, out var acc))
                    finalList.Add(acc);
            }
            foreach (var acc in currentSorted)
            {
                if (seen.Add(acc.Email))
                    finalList.Add(acc);
            }

            for (var i = 0; i < finalList.Count; i++)
                finalList[i].SortOrder = i;

            if (switchToFixedOrder && doc.Preferences.OrderMode == "current_first")
                doc.Preferences.OrderMode = "fixed";

            return finalList.Select(a => a.Email).ToList();
        });
    }

    public (List<string> Order, bool SwitchedToFixedOrder) MoveAccount(
        string sourceEmail, string targetEmail, bool switchToFixedOrder = false)
    {
        var src = Validation.NormalizeEmail(sourceEmail);
        var dst = Validation.NormalizeEmail(targetEmail);
        return Mutate(doc =>
        {
            var currentSorted = SortAccountsUnsafe(doc.Accounts);
            var currentEmails = currentSorted.Select(a => a.Email).ToList();
            var movedEmails = ComputeMovedOrder(currentEmails, src, dst);
            var changed = !currentEmails.SequenceEqual(movedEmails, StringComparer.OrdinalIgnoreCase);
            if (!changed)
                return (currentEmails, false);

            var byEmail = currentSorted.ToDictionary(a => a.Email, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < movedEmails.Count; i++)
            {
                if (byEmail.TryGetValue(movedEmails[i], out var acc))
                    acc.SortOrder = i;
            }

            var switched = false;
            if (switchToFixedOrder && doc.Preferences.OrderMode == "current_first")
            {
                doc.Preferences.OrderMode = "fixed";
                switched = true;
            }
            return (movedEmails, switched);
        });
    }

    public string AddAccount(string email, string alias)
    {
        var key = Validation.NormalizeEmail(email);
        var lbl = Validation.ValidateLabel(alias);
        return Mutate(doc =>
        {
            if (doc.Accounts.Any(a => a.Email.Equals(key, StringComparison.OrdinalIgnoreCase)))
                throw new DomainException("account_exists", "This account is already recorded.");
            doc.Accounts.Add(new AccountEntry { Email = key, Alias = lbl, FirstSeen = NowStamp() });
            doc.RemovedEmails.Remove(key);
            return key;
        });
    }

    public string RenameAccount(string email, string alias)
    {
        var key = Validation.NormalizeEmail(email);
        var lbl = Validation.ValidateLabel(alias);
        return Mutate(doc =>
        {
            var acc = doc.Accounts.FirstOrDefault(a => a.Email.Equals(key, StringComparison.OrdinalIgnoreCase))
                ?? throw new DomainException("account_missing", "This account is not recorded.");
            acc.Alias = lbl;
            return key;
        });
    }

    public string SetAccountNote(string email, string? note)
    {
        var key = Validation.NormalizeEmail(email);
        var cleaned = Validation.SanitizeNote(note);
        return Mutate(doc =>
        {
            var acc = doc.Accounts.FirstOrDefault(a => a.Email.Equals(key, StringComparison.OrdinalIgnoreCase))
                ?? throw new DomainException("account_missing", "This account is not recorded.");
            acc.Note = cleaned;
            return cleaned;
        });
    }

    public AccountEntry RemoveAccount(string email)
    {
        var key = Validation.NormalizeEmail(email);
        return Mutate(doc =>
        {
            var idx = doc.Accounts.FindIndex(a => a.Email.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) throw new DomainException("account_missing", "This account is not recorded.");
            var removed = doc.Accounts[idx];
            doc.Accounts.RemoveAt(idx);
            doc.RemovedEmails.Add(key);
            return removed;
        });
    }

    public string RestoreRemoved(AccountEntry entry)
    {
        var key = Validation.NormalizeEmail(entry.Email);
        return Mutate(doc =>
        {
            if (!doc.RemovedEmails.Contains(key) ||
                doc.Accounts.Any(a => a.Email.Equals(key, StringComparison.OrdinalIgnoreCase)))
            {
                throw new DomainException("undo_changed", "The local record has changed since removal.");
            }
            doc.Accounts.Add(new AccountEntry
            {
                Email = key,
                Alias = entry.Alias,
                Note = Validation.SanitizeNote(entry.Note),
                SortOrder = entry.SortOrder,
                FirstSeen = string.IsNullOrWhiteSpace(entry.FirstSeen) ? NowStamp() : entry.FirstSeen,
                Snapshot = entry.Snapshot,
                QuotaValue = entry.QuotaValue,
            });
            doc.RemovedEmails.Remove(key);
            return key;
        });
    }

    public (int Added, int SkippedExisting) MergeCatalog(IReadOnlyList<(string Email, string Alias)> entries) =>
        MergeCatalog(entries.Select(e => (e.Email, e.Alias, string.Empty)).ToList());

    public (int Added, int SkippedExisting) MergeCatalog(IReadOnlyList<(string Email, string Alias, string Note)> entries)
    {
        return Mutate(doc =>
        {
            var added = 0;
            var byEmail = doc.Accounts.ToDictionary(a => a.Email, StringComparer.OrdinalIgnoreCase);
            var baseTime = DateTimeOffset.UtcNow;
            for (var i = 0; i < entries.Count; i++)
            {
                var (email, alias, rawNote) = entries[i];
                var note = Validation.SanitizeNote(rawNote);
                doc.RemovedEmails.Remove(email);
                if (!byEmail.TryGetValue(email, out var existingAcc))
                {
                    var created = new AccountEntry
                    {
                        Email = email,
                        Alias = alias,
                        Note = note,
                        FirstSeen = baseTime.AddTicks(i).ToString("O"),
                    };
                    doc.Accounts.Add(created);
                    byEmail[email] = created;
                    added++;
                }
                else if (string.IsNullOrWhiteSpace(existingAcc.Note) && !string.IsNullOrEmpty(note))
                {
                    existingAcc.Note = note;
                }
            }
            return (added, entries.Count - added);
        });
    }

    public void RecordDefaultObservation(QueryObservation observation)
    {
        var key = Validation.NormalizeEmail(observation.Email);
        Mutate(doc =>
        {
            if (!doc.RemovedEmails.Contains(key) &&
                !doc.Accounts.Any(a => a.Email.Equals(key, StringComparison.OrdinalIgnoreCase)))
            {
                doc.Accounts.Add(new AccountEntry
                {
                    Email = key,
                    Alias = Validation.DefaultAliasForEmail(key),
                    FirstSeen = NowStamp(),
                });
            }
            RecordQuotaUnsafe(doc, key, observation.Snapshot);
            if (doc.LastDefaultObservation is null ||
                string.CompareOrdinal(observation.Snapshot.CapturedAt, doc.LastDefaultObservation.CapturedAt) >= 0)
            {
                doc.LastDefaultObservation = new DefaultObservationRecord
                {
                    Email = key,
                    CapturedAt = observation.Snapshot.CapturedAt,
                };
            }
        });
    }

    internal static bool RecordQuotaUnsafe(StoreDocument doc, string email, QuotaSnapshot snapshot)
    {
        var acc = doc.Accounts.FirstOrDefault(a => a.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
        if (acc is null || snapshot.Quota.Count == 0) return false;
        if (acc.Snapshot is not null &&
            string.CompareOrdinal(snapshot.CapturedAt, acc.Snapshot.CapturedAt) < 0)
        {
            return false;
        }
        var copy = new QuotaSnapshot
        {
            CapturedAt = snapshot.CapturedAt,
            PlanTier = snapshot.PlanTier ?? acc.Snapshot?.PlanTier,
            ConversationId = snapshot.ConversationId,
            Quota = Validation.CleanQuota(snapshot.Quota),
        };
        if (copy.Quota.Count == 0) return false;
        acc.Snapshot = copy;
        return true;
    }

    public double GetLastQueryFinishedUnix() => ReadSnapshot().Preferences.LastQueryFinishedUnix;

    public void MarkQueryFinishedUnix(double unixSeconds)
    {
        Mutate(doc =>
        {
            if (unixSeconds > doc.Preferences.LastQueryFinishedUnix)
                doc.Preferences.LastQueryFinishedUnix = unixSeconds;
        });
    }

    public void BindConversation(string cid, string alias)
    {
        var validId = Validation.ValidateConversationId(cid);
        var validAlias = Validation.ValidateLabel(alias);
        Mutate(doc =>
        {
            var existing = doc.Bindings.FirstOrDefault(b => b.Conversation.Equals(validId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) existing.Alias = validAlias;
            else doc.Bindings.Add(new ConversationBinding { Conversation = validId, Alias = validAlias });
        });
    }

    public bool UnbindConversation(string cid)
    {
        var validId = Validation.ValidateConversationId(cid);
        return Mutate(doc => doc.Bindings.RemoveAll(b => b.Conversation.Equals(validId, StringComparison.OrdinalIgnoreCase)) > 0);
    }
}
