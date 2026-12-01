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

    public List<AccountEntry> ListAccounts()
    {
        var doc = ReadSnapshot();
        return doc.Accounts
            .OrderBy(a => a.FirstSeen, StringComparer.Ordinal)
            .ThenBy(a => a.Email, StringComparer.OrdinalIgnoreCase)
            .ToList();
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
                FirstSeen = string.IsNullOrWhiteSpace(entry.FirstSeen) ? NowStamp() : entry.FirstSeen,
                Snapshot = entry.Snapshot,
                QuotaValue = entry.QuotaValue,
            });
            doc.RemovedEmails.Remove(key);
            return key;
        });
    }

    public (int Added, int SkippedExisting) MergeCatalog(IReadOnlyList<(string Email, string Alias)> entries)
    {
        return Mutate(doc =>
        {
            var added = 0;
            var existing = doc.Accounts.Select(a => a.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var baseTime = DateTimeOffset.UtcNow;
            for (var i = 0; i < entries.Count; i++)
            {
                var (email, alias) = entries[i];
                doc.RemovedEmails.Remove(email);
                if (existing.Add(email))
                {
                    doc.Accounts.Add(new AccountEntry
                    {
                        Email = email,
                        Alias = alias,
                        FirstSeen = baseTime.AddTicks(i).ToString("O"),
                    });
                    added++;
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
