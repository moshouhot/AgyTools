using System.Text.Json.Serialization;

namespace AgyTools.Core.Models;

public class DomainException : Exception
{
    public string Code { get; }
    public string? CliVersion { get; init; }

    public DomainException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}

public static class AppConstants
{
    public const string Version = "1.2.20";
    public const string CredentialTarget = "gemini:antigravity";
    public const string UnifiedCredentialTarget = "gemini:antigravity-unified";
    public const string UnifiedCredentialUser = "antigravity-unified";
    public const string UnifiedSessionFlagFileName = "antigravity-unified-session";
    public const string WindowsLoginFormat = "agytools.windows-login.v1";
    public const string DpapiProfileFormat = "agytools.dpapi-profile.v1";
    public const string CatalogFormat = "agytools.accounts";
    public const int CatalogVersion = 1;
    public const string BundleFormat = "agytools.bundle";
    public const int BundleVersion = 1;
    public const string ReleaseNotesUrl = "https://antigravity.google/docs/cli/commands/changelog/";
    public const string HookName = "agytools-telegram";

    public static readonly string[] SwitchGuideSteps =
    [
        "Let running tasks finish and open the official agy terminal.",
        "Enter /logout yourself only if ready to clear the current saved sign-in.",
        "Open agy again and sign in through Google with the intended account.",
        "Verify the identity in agy; use /usage for its live quota.",
    ];
}

public sealed class QuotaBucket
{
    [JsonPropertyName("remaining_fraction")]
    public double? RemainingFraction { get; set; }

    [JsonPropertyName("remaining_amount")]
    public double? RemainingAmount { get; set; }

    [JsonPropertyName("reset_time")]
    public string? ResetTime { get; set; }

    [JsonPropertyName("disabled")]
    public bool Disabled { get; set; }
}

public sealed class QuotaSnapshot
{
    [JsonPropertyName("captured_at")]
    public string CapturedAt { get; set; } = string.Empty;

    [JsonPropertyName("plan_tier")]
    public string? PlanTier { get; set; }

    [JsonPropertyName("conversation_id")]
    public string? ConversationId { get; set; }

    [JsonPropertyName("quota")]
    public Dictionary<string, QuotaBucket> Quota { get; set; } = new(StringComparer.Ordinal);
}

public sealed class BucketCapacitySample
{
    [JsonPropertyName("prior_full_usd")]
    public double PriorFullUsd { get; set; }

    [JsonPropertyName("prior_weight")]
    public double PriorWeight { get; set; }

    [JsonPropertyName("last_reset_time")]
    public string? LastResetTime { get; set; }

    [JsonPropertyName("last_window_usd")]
    public double LastWindowUsd { get; set; }

    [JsonPropertyName("last_window_weight")]
    public double LastWindowWeight { get; set; }

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; set; } = string.Empty;

    [JsonIgnore]
    public double TotalWeight => PriorWeight + LastWindowWeight;

    [JsonIgnore]
    public double EffectiveFullUsd =>
        TotalWeight > 0 ? (PriorFullUsd * PriorWeight + LastWindowUsd * LastWindowWeight) / TotalWeight : 0;
}

public sealed class AccountQuotaValueEstimate
{
    [JsonPropertyName("available_5h_usd")]
    public double Available5hUsd { get; set; }

    [JsonPropertyName("available_weekly_usd")]
    public double AvailableWeeklyUsd { get; set; }

    [JsonPropertyName("full_5h_usd")]
    public double Full5hUsd { get; set; }

    [JsonPropertyName("full_weekly_usd")]
    public double FullWeeklyUsd { get; set; }

    [JsonPropertyName("gemini_avail_5h_usd")]
    public double GeminiAvailable5hUsd { get; set; }

    [JsonPropertyName("gemini_avail_weekly_usd")]
    public double GeminiAvailableWeeklyUsd { get; set; }

    [JsonPropertyName("third_party_avail_5h_usd")]
    public double ThirdPartyAvailable5hUsd { get; set; }

    [JsonPropertyName("third_party_avail_weekly_usd")]
    public double ThirdPartyAvailableWeeklyUsd { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("computed_at")]
    public string ComputedAt { get; set; } = string.Empty;

    [JsonPropertyName("calibrations")]
    public Dictionary<string, BucketCapacitySample> Calibrations { get; set; } = new(StringComparer.Ordinal);
}

public sealed class AccountEntry
{
    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("alias")]
    public string Alias { get; set; } = string.Empty;

    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    [JsonPropertyName("sort_order")]
    public int? SortOrder { get; set; }

    [JsonPropertyName("first_seen")]
    public string FirstSeen { get; set; } = string.Empty;

    [JsonPropertyName("snapshot")]
    public QuotaSnapshot? Snapshot { get; set; }

    [JsonPropertyName("quota_value")]
    public AccountQuotaValueEstimate? QuotaValue { get; set; }
}

public sealed class DefaultObservationRecord
{
    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("captured_at")]
    public string CapturedAt { get; set; } = string.Empty;
}

public sealed class ProfileIndexEntry
{
    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("active")]
    public string Active { get; set; } = string.Empty;

    [JsonPropertyName("previous")]
    public string? Previous { get; set; }
}

public sealed class WindowsCredentialData : IEquatable<WindowsCredentialData>
{
    [JsonPropertyName("data")]
    public string Data { get; set; } = string.Empty;

    [JsonPropertyName("user")]
    public string? User { get; set; }

    [JsonPropertyName("persist")]
    public int Persist { get; set; } = 2;

    [JsonPropertyName("comment")]
    public string? Comment { get; set; }

    public bool Equals(WindowsCredentialData? other) =>
        other is not null &&
        Data == other.Data &&
        User == other.User &&
        Persist == other.Persist &&
        Comment == other.Comment;

    public override bool Equals(object? obj) => Equals(obj as WindowsCredentialData);
    public override int GetHashCode() => HashCode.Combine(Data, User, Persist, Comment);
}

public sealed class LoginProfilePayload : IEquatable<LoginProfilePayload>
{
    [JsonPropertyName("format")]
    public string Format { get; set; } = AppConstants.WindowsLoginFormat;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("windows")]
    public WindowsCredentialData Windows { get; set; } = new();

    public bool Equals(LoginProfilePayload? other) =>
        other is not null &&
        Format == other.Format &&
        Email == other.Email &&
        Windows.Equals(other.Windows);

    public override bool Equals(object? obj) => Equals(obj as LoginProfilePayload);
    public override int GetHashCode() => HashCode.Combine(Format, Email, Windows);
}

public sealed class QueryObservation
{
    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("snapshot")]
    public QuotaSnapshot Snapshot { get; set; } = new();

    [JsonPropertyName("quota_ready")]
    public bool QuotaReady { get; set; }

    [JsonPropertyName("cli_version")]
    public string? CliVersion { get; set; }

    [JsonPropertyName("quota_error")]
    public string? QuotaError { get; set; }

    [JsonIgnore]
    public string? VerificationUrl { get; set; }

    [JsonPropertyName("profile_updated")]
    public bool? ProfileUpdated { get; set; }
}

public sealed class VerifiedVersionEntry
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("mtime_utc_ticks")]
    public long MtimeUtcTicks { get; set; }

    [JsonPropertyName("verified_at")]
    public string VerifiedAt { get; set; } = string.Empty;
}

public sealed class UpdateRecord
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("before")]
    public string Before { get; set; } = string.Empty;

    [JsonPropertyName("after")]
    public string? After { get; set; }

    [JsonPropertyName("exit_code")]
    public int? ExitCode { get; set; }

    [JsonPropertyName("running_pids")]
    public List<int>? RunningPids { get; set; }

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("output")]
    public string Output { get; set; } = string.Empty;
}

public sealed class ConversationBinding
{
    [JsonPropertyName("conversation")]
    public string Conversation { get; set; } = string.Empty;

    [JsonPropertyName("alias")]
    public string Alias { get; set; } = string.Empty;
}

public sealed class AppPreferences
{
    [JsonPropertyName("selected_cli_path")]
    public string? SelectedCliPath { get; set; }

    [JsonPropertyName("auto_save_profile")]
    public bool AutoSaveProfile { get; set; } = true;

    [JsonPropertyName("start_with_windows")]
    public bool StartWithWindows { get; set; }

    [JsonPropertyName("intended_email")]
    public string? IntendedEmail { get; set; }

    [JsonPropertyName("order_mode")]
    public string OrderMode { get; set; } = "fixed";

    [JsonPropertyName("minimize_to_tray")]
    public bool MinimizeToTray { get; set; }

    [JsonPropertyName("auto_refresh_enabled")]
    public bool AutoRefreshEnabled { get; set; } = true;

    [JsonPropertyName("auto_refresh_minutes")]
    public int AutoRefreshMinutes { get; set; } = 15;

    [JsonPropertyName("skip_starter_auto_refresh")]
    public bool SkipStarterAutoRefresh { get; set; }

    [JsonPropertyName("quota_alerts_enabled")]
    public bool QuotaAlertsEnabled { get; set; } = true;

    [JsonPropertyName("telegram_enabled")]
    public bool TelegramEnabled { get; set; }

    [JsonPropertyName("telegram_last_workspace")]
    public string? TelegramLastWorkspace { get; set; }

    [JsonPropertyName("last_page")]
    public string LastPage { get; set; } = "accounts";

    [JsonPropertyName("window_left")]
    public double? WindowLeft { get; set; }

    [JsonPropertyName("window_top")]
    public double? WindowTop { get; set; }

    [JsonPropertyName("window_width")]
    public double? WindowWidth { get; set; }

    [JsonPropertyName("window_height")]
    public double? WindowHeight { get; set; }

    [JsonPropertyName("last_query_finished_unix")]
    public double LastQueryFinishedUnix { get; set; }

    [JsonPropertyName("last_update")]
    public UpdateRecord? LastUpdate { get; set; }

    [JsonPropertyName("legacy_python_migrated")]
    public bool LegacyPythonMigrated { get; set; }

    [JsonPropertyName("legacy_python_migration_version")]
    public int LegacyPythonMigrationVersion { get; set; }

    [JsonPropertyName("legacy_python_migration_source")]
    public string? LegacyPythonMigrationSource { get; set; }
}

public sealed class RecoveryNotice
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("marker")]
    public string MarkerPath { get; set; } = string.Empty;

    [JsonPropertyName("backup")]
    public string? BackupPath { get; set; }

    [JsonPropertyName("previous_email")]
    public string? PreviousEmail { get; set; }

    [JsonPropertyName("target_email")]
    public string TargetEmail { get; set; } = string.Empty;

    [JsonPropertyName("previous_present")]
    public bool PreviousPresent { get; set; }

    [JsonPropertyName("previous_fingerprint")]
    public string? PreviousFingerprint { get; set; }

    [JsonPropertyName("previous_refresh_token_hash")]
    public string? PreviousRefreshTokenHash { get; set; }

    [JsonPropertyName("target_fingerprint")]
    public string TargetFingerprint { get; set; } = string.Empty;

    [JsonPropertyName("target_refresh_token_hash")]
    public string? TargetRefreshTokenHash { get; set; }

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; set; }

    [JsonPropertyName("can_restore")]
    public bool CanRestore { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = "pending";

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class StoreDocument
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("accounts")]
    public List<AccountEntry> Accounts { get; set; } = [];

    [JsonPropertyName("profiles")]
    public Dictionary<string, ProfileIndexEntry> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("removed_emails")]
    public HashSet<string> RemovedEmails { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("skip_auto_emails")]
    public HashSet<string> SkipAutoEmails { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("last_default_observation")]
    public DefaultObservationRecord? LastDefaultObservation { get; set; }

    [JsonPropertyName("bindings")]
    public List<ConversationBinding> Bindings { get; set; } = [];

    [JsonPropertyName("verified_versions")]
    public Dictionary<string, VerifiedVersionEntry> VerifiedVersions { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("preferences")]
    public AppPreferences Preferences { get; set; } = new();
}
