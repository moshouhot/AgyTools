using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public sealed record AccountExportResult(int Accounts, int Snapshots, int Profiles, string File);
public sealed record AccountBundlePreview(int Accounts, int Profiles, int Snapshots, string? ExportedUtc, List<string> ProfileEmails);
public sealed record AccountImportResult(int AccountsAdded, int AccountsExisting, int SnapshotsImported, int ProfilesAdded, int ProfilesUpdated, int ProfilesSkipped);

/// <summary>
/// Full account library transfer (.zip with raw login JSONs + quota snapshots, modeled on CodexTools AccountTransferService).
/// </summary>
public sealed class TransferService
{
    private readonly StateStore _store;
    private readonly ProfileService _profiles;

    public TransferService(StateStore store, ProfileService profiles)
    {
        _store = store;
        _profiles = profiles;
    }

    private static string EmailHash(string email) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant())))[..24].ToLowerInvariant();

    private static void ValidateZipEntryName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.StartsWith('/') || name.StartsWith('\\') || name.Contains(':'))
            throw new DomainException("invalid_bundle", "Archive contains an illegal path.");
        var segments = name.Replace('\\', '/').Split('/');
        if (segments.Contains("..", StringComparer.Ordinal))
            throw new DomainException("invalid_bundle", "Archive contains a path traversal entry.");
    }

    private static List<(string Email, string Alias, string Note)> ParseCatalogJson(string raw)
    {
        JsonObject obj;
        try
        {
            obj = JsonNode.Parse(raw) as JsonObject
                ?? throw new DomainException("invalid_bundle", "Bundle catalog is not valid UTF-8 JSON.");
        }
        catch (DomainException) { throw; }
        catch { throw new DomainException("invalid_bundle", "Bundle catalog is not valid UTF-8 JSON."); }

        if (obj["format"]?.GetValue<string>() != AppConstants.CatalogFormat ||
            obj["version"]?.GetValue<int>() != AppConstants.CatalogVersion ||
            obj["accounts"] is not JsonArray arr)
        {
            throw new DomainException("invalid_bundle", "Unsupported bundle catalog format.");
        }

        var entries = new List<(string, string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in arr)
        {
            if (node is not JsonObject item) continue;
            var email = Validation.NormalizeEmail(item["email"]?.GetValue<string>());
            var alias = Validation.ValidateLabel(item["alias"]?.GetValue<string>());
            var note = Validation.SanitizeNote(item["note"]?.GetValue<string>());
            if (seen.Add(email)) entries.Add((email, alias, note));
        }
        return entries;
    }

    public AccountExportResult ExportAccountsZip(string targetPath, bool replace = false)
    {
        var full = Path.GetFullPath(targetPath);
        if (!replace && File.Exists(full))
            throw new DomainException("export_exists", "Choose a new file; existing file was not overwritten.");
        var accounts = _store.ListAccounts();
        if (accounts.Count == 0)
            throw new DomainException("export_empty", "No accounts available to export.");
        var managed = _profiles.ListProfilesWithPreviousFlag();

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var tmp = Path.Combine(Path.GetDirectoryName(full)!, $".agy-accounts-{Guid.NewGuid():N}.tmp");
        var snapCount = 0;
        var profCount = 0;
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var catDoc = new CatalogDocument
                {
                    Format = AppConstants.CatalogFormat,
                    Version = AppConstants.CatalogVersion,
                    Accounts = accounts.Select(a => new CatalogAccountItem
                    {
                        Email = a.Email,
                        Alias = a.Alias,
                        Note = Validation.SanitizeNote(a.Note),
                    }).ToList(),
                };
                WriteZipText(zip, "catalog.json", JsonSerializer.Serialize(catDoc, AtomicFiles.JsonIndented) + "\n");

                foreach (var acc in accounts)
                {
                    var h = EmailHash(acc.Email);
                    if (acc.Snapshot is not null && acc.Snapshot.Quota.Count > 0)
                    {
                        WriteZipText(zip, $"snapshots/{h}.json",
                            JsonSerializer.Serialize(new { email = acc.Email, snapshot = acc.Snapshot }, AtomicFiles.JsonIndented) + "\n");
                        snapCount++;
                    }
                    if (managed.ContainsKey(acc.Email))
                    {
                        var payload = _profiles.Load(acc.Email);
                        WriteZipText(zip, $"profiles/{h}.json", JsonSerializer.Serialize(payload, AtomicFiles.JsonIndented) + "\n");
                        profCount++;
                    }
                }

                var manifest = new BundleManifest
                {
                    Format = AppConstants.BundleFormat,
                    Version = AppConstants.BundleVersion,
                    ExportedUtc = DateTimeOffset.UtcNow.ToString("O"),
                    AccountCount = accounts.Count,
                    SnapshotCount = snapCount,
                    ProfileCount = profCount,
                    IncludesProfiles = profCount > 0,
                    IncludesSnapshots = snapCount > 0,
                };
                WriteZipText(zip, "manifest.json", JsonSerializer.Serialize(manifest, AtomicFiles.JsonIndented) + "\n");
            }
            if (!replace && File.Exists(full))
                throw new DomainException("export_exists", "Choose a new file; existing file was not overwritten.");
            File.Move(tmp, full, overwrite: replace);
            return new AccountExportResult(accounts.Count, snapCount, profCount, full);
        }
        catch (DomainException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DomainException("export_unavailable", "Could not write the account archive.", ex);
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }
    }

    public static AccountBundlePreview InspectAccountsZip(string sourcePath)
    {
        if (!File.Exists(sourcePath))
            throw new DomainException("import_unavailable", "Could not find the selected archive file.");
        try
        {
            using var zip = ZipFile.OpenRead(sourcePath);
            foreach (var entry in zip.Entries) ValidateZipEntryName(entry.FullName);
            var manifestEntry = zip.GetEntry("manifest.json")
                ?? throw new DomainException("invalid_bundle", "Archive is missing manifest.json.");
            var catalogEntry = zip.GetEntry("catalog.json")
                ?? throw new DomainException("invalid_bundle", "Archive is missing catalog.json.");

            var manifest = JsonSerializer.Deserialize<BundleManifest>(ReadZipText(manifestEntry), AtomicFiles.JsonIndented);
            if (manifest is null || manifest.Format != AppConstants.BundleFormat || manifest.Version != AppConstants.BundleVersion)
                throw new DomainException("invalid_bundle", "Unsupported AgyTools archive version.");

            var catalog = ParseCatalogJson(ReadZipText(catalogEntry));
            var profileEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var snapCount = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.StartsWith("snapshots/", StringComparison.Ordinal) && entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    snapCount++;
                else if (entry.FullName.StartsWith("profiles/", StringComparison.Ordinal) && entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    if (entry.Length > 65536) throw new DomainException("invalid_bundle", "Profile entry exceeds size limit.");
                    var payload = JsonSerializer.Deserialize<LoginProfilePayload>(ReadZipText(entry), AtomicFiles.JsonIndented);
                    profileEmails.Add(Validation.ValidateProfilePayload(payload).Email);
                }
            }
            return new AccountBundlePreview(catalog.Count, profileEmails.Count, snapCount, manifest.ExportedUtc, profileEmails.OrderBy(e => e).ToList());
        }
        catch (DomainException) { throw; }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            throw new DomainException("invalid_bundle", "The selected file is not a valid AgyTools account archive.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DomainException("import_unavailable", "Could not read the account archive.", ex);
        }
    }

    public AccountImportResult ImportAccountsZip(string sourcePath, bool overwriteProfiles = true)
    {
        InspectAccountsZip(sourcePath);
        using var zip = ZipFile.OpenRead(sourcePath);
        var catalogEntries = ParseCatalogJson(ReadZipText(zip.GetEntry("catalog.json")!));
        var (addedAccounts, existingAccounts) = _store.MergeCatalog(catalogEntries);

        var importedSnaps = 0;
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("snapshots/", StringComparison.Ordinal) && e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var node = JsonNode.Parse(ReadZipText(entry)) as JsonObject;
                var email = Validation.NormalizeEmail(node?["email"]?.GetValue<string>());
                var snap = node?["snapshot"]?.Deserialize<QuotaSnapshot>(AtomicFiles.JsonIndented);
                if (snap is null || string.IsNullOrWhiteSpace(snap.CapturedAt)) continue;
                var changed = _store.Mutate(doc => StateStore.RecordQuotaUnsafe(doc, email, snap));
                if (changed) importedSnaps++;
            }
            catch { }
        }

        var addedProf = 0;
        var updatedProf = 0;
        var skippedProf = 0;
        var existingProfs = _profiles.ListProfilesWithPreviousFlag().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("profiles/", StringComparison.Ordinal) && e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            var payload = Validation.ValidateProfilePayload(
                JsonSerializer.Deserialize<LoginProfilePayload>(ReadZipText(entry), AtomicFiles.JsonIndented));
            var existed = existingProfs.Contains(payload.Email);
            try
            {
                var changed = _profiles.SaveProfile(payload, imported: true, overwriteImported: overwriteProfiles);
                if (changed)
                {
                    if (existed) updatedProf++; else addedProf++;
                }
                else skippedProf++;
            }
            catch (DomainException ex) when (ex.Code == "profile_exists")
            {
                skippedProf++;
            }
        }

        return new AccountImportResult(addedAccounts, existingAccounts, importedSnaps, addedProf, updatedProf, skippedProf);
    }

    private static void WriteZipText(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string ReadZipText(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed class CatalogAccountItem
    {
        [JsonPropertyName("email")] public string Email { get; set; } = string.Empty;
        [JsonPropertyName("alias")] public string Alias { get; set; } = string.Empty;
        [JsonPropertyName("note")] public string Note { get; set; } = string.Empty;
    }

    private sealed class CatalogDocument
    {
        [JsonPropertyName("format")] public string Format { get; set; } = AppConstants.CatalogFormat;
        [JsonPropertyName("version")] public int Version { get; set; } = AppConstants.CatalogVersion;
        [JsonPropertyName("accounts")] public List<CatalogAccountItem> Accounts { get; set; } = [];
    }

    private sealed class BundleManifest
    {
        [JsonPropertyName("format")] public string Format { get; set; } = string.Empty;
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("exported_utc")] public string? ExportedUtc { get; set; }
        [JsonPropertyName("account_count")] public int AccountCount { get; set; }
        [JsonPropertyName("snapshot_count")] public int SnapshotCount { get; set; }
        [JsonPropertyName("profile_count")] public int ProfileCount { get; set; }
        [JsonPropertyName("includes_profiles")] public bool IncludesProfiles { get; set; }
        [JsonPropertyName("includes_snapshots")] public bool IncludesSnapshots { get; set; }
    }
}
