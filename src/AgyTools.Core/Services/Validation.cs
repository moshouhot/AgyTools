using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public static partial class Validation
{
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:[-+][a-zA-Z0-9.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    public static string NormalizeEmail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new DomainException("invalid_email", "Enter a valid email address.");
        var trimmed = value.Trim();
        if (!EmailRegex().IsMatch(trimmed))
            throw new DomainException("invalid_email", "Enter a valid email address.");
        return trimmed.ToLowerInvariant();
    }

    public static string ValidateLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new DomainException("invalid_label", "Enter a printable label of 1 to 64 characters.");
        var trimmed = value.Trim();
        if (trimmed.Length is < 1 or > 64 || trimmed.Any(char.IsControl))
            throw new DomainException("invalid_label", "Enter a printable label of 1 to 64 characters.");
        return trimmed;
    }

    public const int MaxNoteLength = 60;

    public static string SanitizeNote(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var sb = new StringBuilder(Math.Min(value.Length, MaxNoteLength));
        var prevSpace = false;
        foreach (var ch in value)
        {
            if (ch is '\r' or '\n' or '\t' or ' ')
            {
                if (sb.Length > 0 && !prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            if (char.IsControl(ch)) continue;
            sb.Append(ch);
            prevSpace = false;
            if (sb.Length >= MaxNoteLength) break;
        }
        return sb.ToString().Trim();
    }

    public static string ValidateConversationId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Guid.TryParse(value.Trim(), out var guid))
            throw new DomainException("invalid_conversation_id", "Use an exact conversation UUID.");
        return guid.ToString("D");
    }

    public static bool IsRecognizedVersion(string? value) =>
        !string.IsNullOrWhiteSpace(value) && VersionRegex().IsMatch(value.Trim());

    public static string DefaultAliasForEmail(string email)
    {
        var at = email.IndexOf('@');
        var prefix = at > 0 ? email[..at] : email;
        if (prefix.Length > 48) prefix = prefix[..48];
        return string.IsNullOrWhiteSpace(prefix) || prefix.Any(char.IsControl) ? "Agy" : prefix;
    }

    public static WindowsCredentialData ValidateWindowsCredential(WindowsCredentialData? item)
    {
        if (item is null || item.Persist is not (1 or 2 or 3) || string.IsNullOrWhiteSpace(item.Data))
            throw new DomainException("backup_format", "Not a restorable AGY login backup.");
        try
        {
            var node = JsonNode.Parse(item.Data);
            var refresh = node?["token"]?["refresh_token"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(refresh))
                throw new DomainException("backup_format", "Not a restorable AGY login backup.");
        }
        catch (DomainException) { throw; }
        catch
        {
            throw new DomainException("backup_format", "Not a restorable AGY login backup.");
        }
        return item;
    }

    public static LoginProfilePayload ValidateProfilePayload(LoginProfilePayload? payload)
    {
        if (payload is null || payload.Format != AppConstants.WindowsLoginFormat)
            throw new DomainException("backup_format", "Not a restorable AGY login backup.");
        var normalized = NormalizeEmail(payload.Email);
        if (payload.Email != normalized)
            throw new DomainException("backup_format", "Not a restorable AGY login backup.");
        ValidateWindowsCredential(payload.Windows);
        return payload;
    }

    public static string? ComputeWindowsFingerprint(WindowsCredentialData? item)
    {
        if (item is null) return null;
        var canonical = JsonSerializer.Serialize(new SortedDictionary<string, object?>
        {
            ["comment"] = item.Comment,
            ["data"] = item.Data,
            ["persist"] = item.Persist,
            ["user"] = item.User,
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static Dictionary<string, QuotaBucket> CleanQuota(Dictionary<string, QuotaBucket>? raw)
    {
        var result = new Dictionary<string, QuotaBucket>(StringComparer.Ordinal);
        if (raw is null) return result;
        foreach (var (key, bucket) in raw)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl) || bucket is null)
                continue;
            double? fraction = bucket.RemainingFraction is >= 0 and <= 1 && double.IsFinite(bucket.RemainingFraction.Value)
                ? bucket.RemainingFraction.Value : null;
            double? amount = bucket.RemainingAmount is >= 0 && double.IsFinite(bucket.RemainingAmount.Value)
                ? bucket.RemainingAmount.Value : null;
            string? reset = null;
            if (!string.IsNullOrWhiteSpace(bucket.ResetTime) &&
                DateTimeOffset.TryParse(bucket.ResetTime, out var parsed) &&
                (bucket.ResetTime.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || bucket.ResetTime.Contains('+') || bucket.ResetTime.LastIndexOf('-') > 10))
            {
                reset = parsed.ToString("O");
            }
            result[key] = new QuotaBucket
            {
                RemainingFraction = fraction,
                RemainingAmount = amount,
                ResetTime = reset,
                Disabled = bucket.Disabled,
            };
        }
        return result;
    }
}
