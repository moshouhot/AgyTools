using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public sealed record CliProbeResult(string Path, string Version, string Mode = "read_only");

public sealed record LoginProgressEvent(string Kind, string? Value = null, double? WaitSeconds = null);

public interface IAgyCliService
{
    string LocateAgy(string? selectedPath = null);
    Task<CliProbeResult> ProbeAsync(string? selectedPath = null, CancellationToken cancellationToken = default);
    bool IsVersionVerified(CliProbeResult probe, StateStore? store = null);
    Task<CliProbeResult> VerifyVersionCompatibilityAsync(string? selectedPath, StateStore store, CancellationToken cancellationToken = default);
    Task<QueryObservation> QueryDefaultAsync(string? selectedPath = null, StateStore? store = null, CancellationToken cancellationToken = default);
    Task<QueryObservation> VerifyDefaultIdentityAsync(string? selectedPath = null, StateStore? store = null, CancellationToken cancellationToken = default) =>
        QueryDefaultAsync(selectedPath, store, cancellationToken);
    Task<(QueryObservation Observation, LoginProfilePayload Renewed)> QueryProfileAsync(
        LoginProfilePayload payload, string? selectedPath = null, StateStore? store = null, CancellationToken cancellationToken = default);
    Task<(QueryObservation Observation, LoginProfilePayload Payload)> QueryNewLoginAsync(
        WindowsCredentialData windows, string? selectedPath = null, StateStore? store = null, CancellationToken cancellationToken = default);
    Task<(QueryObservation Observation, LoginProfilePayload Payload)> AuthorizeIsolatedLoginAsync(
        string? selectedPath, StateStore store, QueryInterval interval,
        Func<string, CancellationToken, Task<string>> getAuthorizationCode,
        Action<LoginProgressEvent>? onProgress = null,
        string? expectedEmail = null,
        CancellationToken cancellationToken = default);
}

public sealed partial class AgyCliService : IAgyCliService
{
    public static readonly HashSet<string> BuiltinVerifiedVersions = new(StringComparer.Ordinal) { "1.5.14", "1.5.15" };
    private const int OutputLimit = 1024 * 1024;

    private static readonly Dictionary<string, string> GroupKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gemini models"] = "gemini",
        ["claude and gpt models"] = "3p",
        ["gemini 4 argon"] = "gemini-argon-wtu",
    };

    private static readonly Dictionary<string, string> WindowKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["weekly limit"] = "weekly",
        ["five hour limit"] = "5h",
        ["5 hour limit"] = "5h",
    };

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"\t+| {2,}", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnsRegex();

    [GeneratedRegex(@"^\d{1,3}(?:\.\d+)?%$", RegexOptions.CultureInvariant)]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"^I\d{4} [^\n]+ server_oauth\.go:\d+\] OAuth: authenticated successfully as (\S+)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex AuthLineRegex();

    [GeneratedRegex(@"^Signed in as:?\s+([^\s()]+@[^\s()]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginStatusEmailRegex();

    [GeneratedRegex(@"authentication required|not (?:logged|signed)[ -]in", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SignedOutRegex();

    [GeneratedRegex(@"proxyconnect|dial tcp|network is unreachable|connection refused|deadline exceeded|timed? ?out|failed to connect|no such host", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NetworkErrorRegex();

    [GeneratedRegex(@"\b429\b|rate[ _-]?limit|too many requests|resource_exhausted", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RateLimitErrorRegex();

    [GeneratedRegex(@"Eligibility check failed:.*not eligible for Antigravity", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EligibilityRegex();

    [GeneratedRegex(@"verify your account", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VerifyAccountRegex();

    [GeneratedRegex(@"https://[^\s\x1b]+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@" Remaining$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemainingSuffixRegex();

    private static readonly string[] SanitizedChildEnvVars =
    [
        "GEMINI_HOME",
        "ANTIGRAVITY_APP_DATA_DIR",
        "AGY_CLI_FORCE_FILE_TOKEN_STORAGE",
        "AGY_ACP_FORCE_FILE_STORAGE",
        "SSH_CONNECTION",
        "SSH_CLIENT",
        "SSH_TTY",
    ];

    private static void ConfigureAgyChildEnv(ProcessStartInfo psi, bool isolatedFileMode)
    {
        foreach (var key in SanitizedChildEnvVars)
            psi.Environment.Remove(key);
        psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        if (isolatedFileMode)
            psi.Environment["SSH_CONNECTION"] = "127.0.0.1 1 127.0.0.1 1";
    }

    private static bool IsIsolatedFileStorageConfirmed(string logs) =>
        logs.Contains("Using file-based token storage because SSH session detected", StringComparison.Ordinal) ||
        logs.Contains("Using file-based token storage because AGY_CLI_FORCE_FILE_TOKEN_STORAGE is set", StringComparison.Ordinal);

    private static string ResolveIsolatedCredReadPath(string geminiDir, string defaultCredPath)
    {
        var unifiedPath = Path.Combine(geminiDir, "antigravity-cli", "antigravity-oauth-token-unified");
        if (File.Exists(unifiedPath)) return unifiedPath;
        return defaultCredPath;
    }

    public static bool IsAllowedVerificationUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;
        return uri.Scheme == "https" && (uri.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) ||
                                         uri.Host.Equals("antigravity.google", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsAllowedAuthorizationUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;
        return uri.Scheme == "https" &&
               uri.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) &&
               (uri.AbsolutePath == "/o/oauth2/auth" || uri.AbsolutePath == "/o/oauth2/v2/auth") &&
               !string.IsNullOrWhiteSpace(uri.Query);
    }

    public string LocateAgy(string? selectedPath = null)
    {
        string candidate;
        if (!string.IsNullOrWhiteSpace(selectedPath))
        {
            if (!Path.IsPathRooted(selectedPath) || !Path.GetFileName(selectedPath).Equals("agy.exe", StringComparison.OrdinalIgnoreCase))
                throw new DomainException("invalid_cli_path", "Select an absolute path to agy.exe.");
            candidate = Path.GetFullPath(selectedPath);
        }
        else
        {
            candidate = FindInPath("agy.exe") ??
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        }
        if (!File.Exists(candidate))
            throw new DomainException("agy_not_found", "agy.exe was not found.");
        return candidate;
    }

    private static string? FindInPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (!Path.IsPathRooted(entry)) continue;
                var candidate = Path.Combine(entry, exeName);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch { }
        }
        return null;
    }

    public async Task<CliProbeResult> ProbeAsync(string? selectedPath = null, CancellationToken cancellationToken = default)
    {
        var exe = LocateAgy(selectedPath);
        var (exitCode, stdout, _) = await RunCaptureAsync(exe, ["--version"], Path.GetDirectoryName(exe)!, null, TimeSpan.FromSeconds(8), cancellationToken);
        var version = stdout.Trim();
        if (exitCode != 0 || !Validation.IsRecognizedVersion(version))
            throw new DomainException("version_unrecognized", "agy.exe did not return a recognized version.");
        return new CliProbeResult(exe, version);
    }

    public bool IsVersionVerified(CliProbeResult probe, StateStore? store = null) => true;

    public async Task<CliProbeResult> VerifyVersionCompatibilityAsync(string? selectedPath, StateStore store, CancellationToken cancellationToken = default)
    {
        var probe = await ProbeAsync(selectedPath, cancellationToken);
        var (_, helpOut, helpErr) = await RunCaptureAsync(probe.Path, ["acp", "--help"], Path.GetDirectoryName(probe.Path)!, null, TimeSpan.FromSeconds(8), cancellationToken);
        var combined = helpOut + "\n" + helpErr;
        if (!combined.Contains("--login", StringComparison.Ordinal) ||
            (!combined.Contains("--gemini-dir", StringComparison.Ordinal) && !combined.Contains("--gemini_dir", StringComparison.Ordinal)))
        {
            throw new DomainException("usage_unverified_version", "This AGY version does not expose isolated acp --login flags.") { CliVersion = probe.Version };
        }

        var tempDir = CreateTempDir("AgyTools-verify-");
        try
        {
            var gemini = Path.Combine(tempDir, "gemini");
            Directory.CreateDirectory(gemini);
            var settings = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settings, "{\"disableSlashCommands\":false}\n", new UTF8Encoding(false));
            var logFile = Path.Combine(tempDir, "agy.log");
            var env = new Dictionary<string, string>
            {
                ["SSH_CONNECTION"] = "127.0.0.1 1 127.0.0.1 1",
                ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true",
            };
            await RunCaptureAsync(
                probe.Path,
                ["--gemini_dir", gemini, "--settings", settings, "--disable-slash-commands=false",
                 "--log-file", logFile, "--output-format", "text", "--print-timeout", "10s", "-p", "/usage"],
                tempDir, env, TimeSpan.FromSeconds(15), cancellationToken);
            var logs = ReadBoundedText(logFile);
            if (!logs.Contains("Using file-based token storage because SSH session detected", StringComparison.Ordinal))
                throw new DomainException("usage_not_isolated", "The CLI did not confirm SSH file-based token storage.");
            if (ExtractAuthenticatedEmail(logs) is not null)
                throw new DomainException("usage_not_isolated", "Empty directory unexpectedly authenticated an account.");

            var fi = new FileInfo(probe.Path);
            store.Mutate(doc =>
            {
                doc.VerifiedVersions[probe.Version] = new VerifiedVersionEntry
                {
                    Path = probe.Path,
                    Size = fi.Length,
                    MtimeUtcTicks = fi.LastWriteTimeUtc.Ticks,
                    VerifiedAt = DateTimeOffset.UtcNow.ToString("O"),
                };
            });
            return probe;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    public static Dictionary<string, QuotaBucket> ParseQuotaReport(string text)
    {
        var raw = new Dictionary<string, QuotaBucket>(StringComparer.Ordinal);
        var clean = AnsiRegex().Replace(text ?? string.Empty, string.Empty);
        foreach (var rawLine in clean.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var fields = ColumnsRegex().Split(line);
            if (fields.Length is not (3 or 4) || !PercentRegex().IsMatch(fields[2])) continue;
            var group = fields[0];
            var window = fields[1];
            if (!double.TryParse(fields[2][..^1], System.Globalization.CultureInfo.InvariantCulture, out var pct)) continue;
            var ratio = pct / 100.0;
            if (ratio < 0 || ratio > 1 || group.Any(char.IsControl) || window.Any(char.IsControl)) continue;
            window = RemainingSuffixRegex().Replace(window, string.Empty);
            if (window.StartsWith(group + " ", StringComparison.Ordinal))
                window = window[(group.Length + 1)..];
            if (!window.Contains("limit", StringComparison.OrdinalIgnoreCase)) continue;
            var key = GroupKeys.TryGetValue(group, out var gk) && WindowKeys.TryGetValue(window, out var wk)
                ? $"{gk}-{wk}"
                : $"{group} · {window}";
            raw[key] = new QuotaBucket
            {
                RemainingFraction = ratio,
                ResetTime = fields.Length == 4 ? fields[3] : null,
            };
        }
        return Validation.CleanQuota(raw);
    }

    public static string? ExtractAuthenticatedEmail(string log)
    {
        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AuthLineRegex().Matches(log ?? string.Empty))
        {
            try { emails.Add(Validation.NormalizeEmail(match.Groups[1].Value)); }
            catch (DomainException) { return null; }
        }
        return emails.Count == 1 ? emails.First() : null;
    }

    public static (string QuotaError, string? VerificationUrl) ClassifyQuotaFailure(string diagnostic, bool isNetwork, int exitCode)
    {
        if (EligibilityRegex().IsMatch(diagnostic ?? string.Empty))
        {
            if (VerifyAccountRegex().IsMatch(diagnostic!))
            {
                string? url = null;
                foreach (Match m in UrlRegex().Matches(diagnostic!))
                {
                    if (IsAllowedVerificationUrl(m.Value)) { url = m.Value; break; }
                }
                return ("usage_verification_required", url);
            }
            return ("usage_ineligible", null);
        }
        if (RateLimitErrorRegex().IsMatch(diagnostic ?? string.Empty))
            return ("usage_rate_limited", null);
        return (isNetwork ? "usage_network" : exitCode == 0 ? "usage_format" : "usage_failed", null);
    }

    public static string? ParseAcpTierResponse(string jsonLine)
    {
        if (string.IsNullOrWhiteSpace(jsonLine)) return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                return null;
            if (!result.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object)
                return null;
            if (!meta.TryGetProperty("antigravity", out var ag) || ag.ValueKind != JsonValueKind.Object)
                return null;
            if (!ag.TryGetProperty("tier", out var tier) || tier.ValueKind != JsonValueKind.Object)
                return null;

            string? name = null;
            if (tier.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                name = nameProp.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(name) &&
                tier.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                name = idProp.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Any(char.IsControl))
                return null;
            return name;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> QueryPlanTierViaAcpAsync(
        string exe, string workingDir, string? isolatedGeminiDir, CancellationToken cancellationToken)
    {
        try
        {
            var logFile = Path.Combine(workingDir, "acp-tier.log");
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("acp");
            psi.ArgumentList.Add("--log-file");
            psi.ArgumentList.Add(logFile);
            ConfigureAgyChildEnv(psi, isolatedFileMode: !string.IsNullOrEmpty(isolatedGeminiDir));
            if (!string.IsNullOrEmpty(isolatedGeminiDir))
            {
                psi.ArgumentList.Add("--gemini-dir");
                psi.ArgumentList.Add(isolatedGeminiDir);
                psi.ArgumentList.Add("--app-data-dir");
                psi.ArgumentList.Add("antigravity-cli");
            }

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(8));
                var drainErr = proc.StandardError.ReadToEndAsync(cts.Token);

                await proc.StandardInput.WriteLineAsync(
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":1,\"clientCapabilities\":{}}}");
                await proc.StandardInput.WriteLineAsync(
                    "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"authenticate\",\"params\":{\"methodId\":\"oauth-personal\"}}");
                await proc.StandardInput.FlushAsync(cts.Token);

                string? tier = null;
                while (!cts.IsCancellationRequested)
                {
                    var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
                    if (line is null) break;
                    if (!line.TrimStart().StartsWith('{')) continue;
                    var parsed = ParseAcpTierResponse(line);
                    if (parsed is not null)
                    {
                        tier = parsed;
                        break;
                    }
                    // Stop as soon as id:2 responds (even if error or missing tier).
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("id", out var idEl) &&
                            idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var idVal) && idVal == 2)
                            break;
                    }
                    catch { }
                }

                try { proc.StandardInput.Close(); } catch { }
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); proc.WaitForExit(1500); } catch { }
                }
                try { _ = await drainErr; } catch { }

                if (!string.IsNullOrEmpty(isolatedGeminiDir))
                {
                    var logs = ReadBoundedText(logFile);
                    if (!IsIsolatedFileStorageConfirmed(logs))
                        return null;
                }
                return tier;
            }
            finally
            {
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); proc.WaitForExit(1500); } catch { }
                }
            }
        }
        catch
        {
            return null;
        }
    }

    public static string? ParseLoginStatusEmail(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        var clean = AnsiRegex().Replace(stdout, string.Empty);
        var match = LoginStatusEmailRegex().Match(clean);
        if (!match.Success) return null;
        var raw = match.Groups[1].Value.TrimEnd('.', ',', ';', ')');
        try { return Validation.NormalizeEmail(raw); }
        catch { return null; }
    }

    private static string? TryGetCachedPlanTier(StateStore? store, string email)
    {
        if (store is null || string.IsNullOrWhiteSpace(email)) return null;
        try
        {
            var tier = store.ReadSnapshot().Accounts
                .FirstOrDefault(a => a.Email.Equals(email, StringComparison.OrdinalIgnoreCase))
                ?.Snapshot?.PlanTier;
            return string.IsNullOrWhiteSpace(tier) ? null : tier;
        }
        catch
        {
            return null;
        }
    }

    public async Task<QueryObservation> VerifyDefaultIdentityAsync(
        string? selectedPath = null, StateStore? store = null, CancellationToken cancellationToken = default)
    {
        var exe = LocateAgy(selectedPath);
        var tempDir = CreateTempDir("AgyTools-id-");
        try
        {
            var (exitCode, stdout, stderr) = await RunCaptureAsync(
                exe, ["login", "--status"], tempDir, extraEnv: null, TimeSpan.FromSeconds(12),
                cancellationToken, isolatedFileMode: false);

            if (exitCode == 0)
            {
                var email = ParseLoginStatusEmail(stdout);
                if (!string.IsNullOrEmpty(email))
                {
                    return new QueryObservation
                    {
                        Email = email,
                        QuotaReady = false,
                        Snapshot = new QuotaSnapshot
                        {
                            CapturedAt = DateTimeOffset.UtcNow.ToString("O"),
                            PlanTier = TryGetCachedPlanTier(store, email),
                        },
                    };
                }
            }
            else
            {
                if (SignedOutRegex().IsMatch(stderr))
                    throw new DomainException("agy_sign_in_required", "The CLI needs an official sign-in.");
                if (RateLimitErrorRegex().IsMatch(stderr))
                    throw new DomainException("usage_rate_limited", "The AGY service rate-limited requests; cooling down.");
                if (NetworkErrorRegex().IsMatch(stderr))
                    throw new DomainException("usage_network", "Could not reach the AGY service to verify identity.");
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }

        // Older agy versions (e.g. 1.5.x) without `login --status` transparently fall back to full `/usage` verification.
        return await QueryDefaultAsync(selectedPath, store, cancellationToken);
    }

    public async Task<QueryObservation> QueryDefaultAsync(string? selectedPath = null, StateStore? store = null, CancellationToken cancellationToken = default)
    {
        var (obs, _) = await QueryInternalAsync(selectedPath, payload: null, store, cancellationToken);
        return obs;
    }

    public async Task<(QueryObservation Observation, LoginProfilePayload Renewed)> QueryProfileAsync(
        LoginProfilePayload payload, string? selectedPath = null, StateStore? store = null, CancellationToken cancellationToken = default)
    {
        Validation.ValidateProfilePayload(payload);
        var (obs, renewed) = await QueryInternalAsync(selectedPath, payload, store, cancellationToken);
        return (obs, renewed!);
    }

    public async Task<(QueryObservation Observation, LoginProfilePayload Payload)> QueryNewLoginAsync(
        WindowsCredentialData windows, string? selectedPath = null, StateStore? store = null, CancellationToken cancellationToken = default)
    {
        Validation.ValidateWindowsCredential(windows);
        var draft = new LoginProfilePayload { Format = AppConstants.WindowsLoginFormat, Email = string.Empty, Windows = windows };
        var (obs, renewed) = await QueryInternalAsync(selectedPath, draft, store, cancellationToken);
        return (obs, renewed!);
    }

    private async Task<(QueryObservation Observation, LoginProfilePayload? Renewed)> QueryInternalAsync(
        string? selectedPath, LoginProfilePayload? payload, StateStore? store, CancellationToken cancellationToken)
    {
        var probe = await ProbeAsync(selectedPath, cancellationToken);

        var tempDir = CreateTempDir("AgyTools-quota-");
        try
        {
            var settings = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settings, "{\"disableSlashCommands\":false}\n", new UTF8Encoding(false));
            var logFile = Path.Combine(tempDir, "agy.log");
            var args = new List<string>
            {
                "--settings", settings, "--disable-slash-commands=false",
                "--log-file", logFile, "--output-format", "text",
                "--print-timeout", "15s", "-p", "/usage",
            };
            string? credPath = null;
            if (payload is not null)
            {
                var gemini = Path.Combine(tempDir, "gemini");
                credPath = Path.Combine(gemini, "antigravity-cli", "antigravity-oauth-token");
                Directory.CreateDirectory(Path.GetDirectoryName(credPath)!);
                File.WriteAllText(credPath, payload.Windows.Data, new UTF8Encoding(false));
                args.InsertRange(0, ["--gemini_dir", gemini]);
            }

            var (exitCode, stdout, stderr) = await RunCaptureAsync(
                probe.Path, args, tempDir, extraEnv: null, TimeSpan.FromSeconds(23), cancellationToken,
                isolatedFileMode: payload is not null);
            var logs = ReadBoundedText(logFile);
            var email = ExtractAuthenticatedEmail(logs);
            if (payload is not null)
            {
                if (!IsIsolatedFileStorageConfirmed(logs))
                    throw new DomainException("usage_not_isolated", "The CLI did not confirm the private file backend.");
                if (email is not null && !string.IsNullOrEmpty(payload.Email) &&
                    !email.Equals(payload.Email, StringComparison.OrdinalIgnoreCase))
                {
                    throw new DomainException("usage_wrong_account", "The CLI returned a different account; nothing was saved.");
                }
            }

            if (SignedOutRegex().IsMatch(stderr))
                throw new DomainException("agy_sign_in_required", "The CLI needs an official sign-in.");
            var isNetwork = NetworkErrorRegex().IsMatch(stderr);
            var isRateLimited = RateLimitErrorRegex().IsMatch(stderr) || RateLimitErrorRegex().IsMatch(logs);
            if (string.IsNullOrEmpty(email))
                throw new DomainException(
                    isRateLimited ? "usage_rate_limited" : isNetwork ? "usage_network" : "usage_identity_unconfirmed",
                    isRateLimited
                        ? "The AGY service rate-limited requests; cooling down."
                        : "The quota result could not be bound to a verified account.");

            LoginProfilePayload? renewed = null;
            if (payload is not null && credPath is not null)
            {
                if (logs.Contains("Failed to save refreshed token", StringComparison.Ordinal))
                    throw new DomainException("usage_profile_save", "The CLI could not save the renewed file login.");
                var actualCredPath = ResolveIsolatedCredReadPath(Path.Combine(tempDir, "gemini"), credPath);
                var rawBytes = File.ReadAllBytes(actualCredPath);
                if (rawBytes.Length > 65536)
                    throw new DomainException("backup_format", "The file login exceeded its size limit.");
                string rawText;
                try { rawText = new UTF8Encoding(false, true).GetString(rawBytes); }
                catch (DecoderFallbackException) { throw new DomainException("backup_format", "The file login has invalid encoding."); }
                var user = payload.Windows.User;
                if (string.IsNullOrEmpty(user) && WindowsCredentialSlot.IsUnifiedCredentialData(rawText))
                    user = AppConstants.UnifiedCredentialUser;
                renewed = Validation.ValidateProfilePayload(new LoginProfilePayload
                {
                    Format = AppConstants.WindowsLoginFormat,
                    Email = email,
                    Windows = new WindowsCredentialData
                    {
                        Data = rawText,
                        Persist = payload.Windows.Persist,
                        User = user,
                        Comment = payload.Windows.Comment,
                    },
                });
            }

            var quota = exitCode == 0 ? ParseQuotaReport(stdout) : new Dictionary<string, QuotaBucket>();
            string? planTier = null;
            if (!string.IsNullOrEmpty(email) && !cancellationToken.IsCancellationRequested)
            {
                planTier = TryGetCachedPlanTier(store, email);
                if (string.IsNullOrEmpty(planTier))
                {
                    var isolatedGemini = payload is not null && credPath is not null
                        ? Path.Combine(tempDir, "gemini")
                        : null;
                    planTier = await QueryPlanTierViaAcpAsync(probe.Path, tempDir, isolatedGemini, cancellationToken);
                }
            }
            var observation = new QueryObservation
            {
                Email = email,
                CliVersion = probe.Version,
                QuotaReady = quota.Count > 0,
                Snapshot = new QuotaSnapshot
                {
                    CapturedAt = DateTimeOffset.UtcNow.ToString("O"),
                    PlanTier = planTier,
                    Quota = quota,
                },
            };
            if (!observation.QuotaReady)
            {
                var (qErr, vUrl) = ClassifyQuotaFailure(stderr, isNetwork, exitCode);
                observation.QuotaError = qErr;
                observation.VerificationUrl = vUrl;
            }
            return (observation, renewed);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    public async Task<(QueryObservation Observation, LoginProfilePayload Payload)> AuthorizeIsolatedLoginAsync(
        string? selectedPath, StateStore store, QueryInterval interval,
        Func<string, CancellationToken, Task<string>> getAuthorizationCode,
        Action<LoginProgressEvent>? onProgress = null,
        string? expectedEmail = null,
        CancellationToken cancellationToken = default)
    {
        var probe = await ProbeAsync(selectedPath, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
            throw new DomainException("login_cancelled", "Login was cancelled; no account was saved.");

        var tempDir = CreateTempDir("AgyTools-login-");
        try
        {
            var gemini = Path.Combine(tempDir, "gemini");
            var logFile = Path.Combine(tempDir, "login.log");
            var psi = new ProcessStartInfo(probe.Path)
            {
                WorkingDirectory = tempDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("acp");
            psi.ArgumentList.Add("--login");
            psi.ArgumentList.Add("--gemini-dir");
            psi.ArgumentList.Add(gemini);
            psi.ArgumentList.Add("--log-file");
            psi.ArgumentList.Add(logFile);
            ConfigureAgyChildEnv(psi, isolatedFileMode: true);

            using var proc = Process.Start(psi) ?? throw new DomainException("agy_launch_failed", "Could not start the official login process.");
            try
            {
                using var loginCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                loginCts.CancelAfter(TimeSpan.FromMinutes(10));
                var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var totalOut = 0;

                var readStdout = Task.Run(async () =>
                {
                    while (true)
                    {
                        var line = await proc.StandardOutput.ReadLineAsync();
                        if (line is null) break;
                        totalOut += line.Length + 1;
                        if (line.Length > 16384 || totalOut > 65536)
                        {
                            urlTcs.TrySetException(new DomainException("login_output", "Unexpected login output; nothing was saved."));
                            return;
                        }
                        foreach (Match m in UrlRegex().Matches(line))
                        {
                            if (IsAllowedAuthorizationUrl(m.Value))
                                urlTcs.TrySetResult(m.Value);
                        }
                    }
                    urlTcs.TrySetException(new DomainException("login_failed", "The official login process ended before returning a Google URL."));
                });

                var drainStderr = proc.StandardError.ReadToEndAsync();
                string authUrl;
                try
                {
                    authUrl = await urlTcs.Task.WaitAsync(loginCts.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new DomainException("login_cancelled", "Login was cancelled; no account was saved.");
                }
                catch (OperationCanceledException)
                {
                    throw new DomainException("login_timeout", "The login timed out; start a new login task.");
                }

                onProgress?.Invoke(new LoginProgressEvent("url", authUrl));
                string code;
                try
                {
                    code = await getAuthorizationCode(authUrl, loginCts.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new DomainException("login_cancelled", "Login was cancelled; no account was saved.");
                }
                catch (OperationCanceledException)
                {
                    throw new DomainException("login_timeout", "The login timed out; start a new login task.");
                }

                if (string.IsNullOrWhiteSpace(code) || code.Length > 16384 || code.IndexOfAny(['\r', '\n', '\0']) >= 0)
                    throw new DomainException("login_code", "Paste one authorization code or callback URL.");

                onProgress?.Invoke(new LoginProgressEvent("verifying"));
                try
                {
                    await proc.StandardInput.WriteLineAsync(code.Trim());
                    await proc.StandardInput.FlushAsync();
                    proc.StandardInput.Close();
                }
                catch (IOException)
                {
                    throw new DomainException("login_failed", "The official login process has ended.");
                }

                try
                {
                    await proc.WaitForExitAsync(loginCts.Token).WaitAsync(TimeSpan.FromSeconds(15), loginCts.Token);
                }
                catch (TimeoutException)
                {
                    throw new DomainException("login_failed", "The official login did not finish.");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new DomainException("login_cancelled", "Login was cancelled; no account was saved.");
                }
                await Task.WhenAll(readStdout, drainStderr);

                if (proc.ExitCode != 0)
                    throw new DomainException("login_failed", "The official login was not completed; start again.");
                if (!IsIsolatedFileStorageConfirmed(ReadBoundedText(logFile)))
                    throw new DomainException("usage_not_isolated", "The private login backend was not confirmed.");

                var defaultCredFile = Path.Combine(gemini, "antigravity-cli", "antigravity-oauth-token");
                var credFile = ResolveIsolatedCredReadPath(gemini, defaultCredFile);
                if (!File.Exists(credFile))
                    throw new DomainException("login_failed", "No token file was written by the login process.");
                var raw = File.ReadAllBytes(credFile);
                if (raw.Length > 65536)
                    throw new DomainException("backup_format", "The file login exceeded its size limit.");
                var rawText = Encoding.UTF8.GetString(raw);
                var isUnified = credFile.EndsWith("-unified", StringComparison.OrdinalIgnoreCase) ||
                                WindowsCredentialSlot.IsUnifiedCredentialData(rawText);
                var windows = new WindowsCredentialData
                {
                    Data = rawText,
                    User = isUnified ? AppConstants.UnifiedCredentialUser : null,
                    Persist = 2,
                };

                onProgress?.Invoke(new LoginProgressEvent("checking"));
                var (obs, payload) = await interval.RunAsync(
                    ct => QueryNewLoginAsync(windows, probe.Path, store, ct),
                    waitSec => onProgress?.Invoke(new LoginProgressEvent("waiting", WaitSeconds: waitSec)),
                    cancellationToken);

                if (!string.IsNullOrWhiteSpace(expectedEmail) &&
                    !obs.Email.Equals(Validation.NormalizeEmail(expectedEmail), StringComparison.OrdinalIgnoreCase))
                {
                    throw new DomainException("login_wrong_account", $"Authorized account {obs.Email} does not match target {expectedEmail}.");
                }
                return (obs, payload);
            }
            finally
            {
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); proc.WaitForExit(2000); } catch { }
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCaptureAsync(
        string exe, IEnumerable<string> args, string workingDir,
        Dictionary<string, string>? extraEnv, TimeSpan timeout, CancellationToken cancellationToken,
        bool? isolatedFileMode = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        if (isolatedFileMode.HasValue)
            ConfigureAgyChildEnv(psi, isolatedFileMode.Value);
        if (extraEnv is not null)
            foreach (var (k, v) in extraEnv) psi.Environment[k] = v;

        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new DomainException("agy_launch_failed", "Could not start agy.exe.");
        }
        catch (DomainException) { throw; }
        catch (Exception ex)
        {
            throw new DomainException("agy_launch_failed", "Could not start agy.exe.", ex);
        }

        using (proc)
        {
            proc.StandardInput.Close();
            var outTask = ReadStreamBoundedAsync(proc.StandardOutput);
            var errTask = ReadStreamBoundedAsync(proc.StandardError);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new DomainException("usage_cancelled", "The quota query was cancelled.");
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new DomainException("usage_timeout", "The Agy quota query timed out.");
            }
            var stdout = await outTask;
            var stderr = await errTask;
            return (proc.ExitCode, stdout, stderr);
        }
    }

    private static async Task<string> ReadStreamBoundedAsync(StreamReader reader)
    {
        var sb = new StringBuilder();
        var buf = new char[4096];
        while (true)
        {
            var n = await reader.ReadAsync(buf, 0, buf.Length);
            if (n == 0) break;
            if (sb.Length + n > OutputLimit)
                throw new DomainException("usage_too_large", "Agy output exceeded the size limit.");
            sb.Append(buf, 0, n);
        }
        return sb.ToString();
    }

    private static string ReadBoundedText(string path)
    {
        if (!File.Exists(path)) return string.Empty;
        var info = new FileInfo(path);
        if (info.Length > OutputLimit)
            throw new DomainException("usage_too_large", "Agy diagnostics exceeded the output limit.");
        return File.ReadAllText(path, Encoding.UTF8);
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
