using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public enum UsageTimeRange
{
    Today,
    Last7Days,
    Last30Days,
    AllTime,
}

public sealed record UsageTokenTotals(
    long UncachedInputTokens,
    long CachedInputTokens,
    long CacheCreationTokens,
    long OutputTokens,
    long ReasoningTokens)
{
    public long TotalTokens => UncachedInputTokens + CachedInputTokens + CacheCreationTokens + OutputTokens;
    public long TotalInputTokens => UncachedInputTokens + CachedInputTokens + CacheCreationTokens;
    public double CacheHitRate => TotalInputTokens > 0 ? (double)CachedInputTokens / TotalInputTokens : 0.0;
}

public sealed record DailyUsagePoint(
    string IsoDay,
    string ShortLabel,
    double CostUsd,
    long TotalTokens,
    int Sessions);

public sealed record AccountUsageSummary(
    string AccountKey,
    string DisplayName,
    int Sessions,
    UsageTokenTotals Totals,
    double CostUsd,
    double CacheSavingsUsd,
    double SharePercent,
    string PrimaryModel);

public sealed record ModelUsageSummary(
    string Model,
    string RateModel,
    int Sessions,
    UsageTokenTotals Totals,
    double CostUsd,
    double CacheSavingsUsd,
    double SharePercent,
    bool IsUnpriced);

public sealed record UsageStatsReport(
    UsageTimeRange Range,
    string? FilterEmail,
    string SinceDay,
    string UntilDay,
    int Sessions,
    int Records,
    int UnpricedRecords,
    UsageTokenTotals Totals,
    double TotalCostUsd,
    double InputCostUsd,
    double CacheReadCostUsd,
    double CacheWriteCostUsd,
    double OutputCostUsd,
    double CacheSavingsUsd,
    IReadOnlyList<DailyUsagePoint> DailySeries,
    IReadOnlyList<AccountUsageSummary> ByAccount,
    IReadOnlyList<ModelUsageSummary> ByModel,
    int ScannedDatabases,
    int ScannedInstances,
    string PricingSource,
    DateTimeOffset? PricingUpdatedAt,
    IReadOnlyList<string> Warnings)
{
    public static UsageStatsReport Empty(UsageTimeRange range, string? filterEmail = null) => new(
        range, filterEmail, "", "", 0, 0, 0,
        new UsageTokenTotals(0, 0, 0, 0, 0),
        0, 0, 0, 0, 0, 0,
        [], [], [], 0, 0, "未加载", null, []);
}

/// <summary>
/// Read-only local usage & API-estimated cost analyzer for T3 Code's isolated Antigravity instances.
/// Mirrors T3 Code's Antigravity SQLite + Protobuf reader, Union-Find deduplication, and LiteLLM pricing table
/// without any external NuGet packages or Google private API calls.
/// Intentionally ignores shared ~/.gemini/antigravity-cli directories so every figure maps cleanly per account.
/// </summary>
public sealed partial class UsageStatsService
{
    public const string LiteLlmRatesUrl =
        "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json";
    private static readonly TimeSpan RatesTtl = TimeSpan.FromHours(24);

    private static readonly Dictionary<int, string> FallbackModelIds = new()
    {
        [246] = "gemini-2.5-pro",
        [312] = "gemini-2.5-flash",
        [313] = "gemini-2.5-flash-thinking",
        [329] = "gemini-2.5-flash-thinking",
        [330] = "gemini-2.5-flash-lite",
        [281] = "claude-sonnet-4",
        [282] = "claude-sonnet-4",
        [290] = "claude-opus-4",
        [291] = "claude-opus-4",
        [333] = "claude-sonnet-4-5",
        [334] = "claude-sonnet-4-5",
        [340] = "claude-haiku-4-5",
        [341] = "claude-haiku-4-5",
        [342] = "gpt-oss-120b-medium",
        [1026] = "claude-opus-4-6",
        [1035] = "claude-sonnet-4-6",
        [1016] = "gemini-3.1-pro",
        [1036] = "gemini-3.1-pro",
        [1037] = "gemini-3.1-pro",
        [1018] = "gemini-3-flash-preview",
        [1084] = "gemini-3-flash-preview",
        [1047] = "gemini-3-flash-preview",
        [1020] = "gemini-3.5-flash-medium",
        [1021] = "gemini-3.1-flash-image",
        [1050] = "gemini-3.1-flash-lite",
        [1071] = "gemini-3.6-flash-high",
        [1072] = "gemini-3.6-flash-medium",
        [1073] = "gemini-3.6-flash-low",
        [1132] = "gemini-3.5-flash-high",
        [1133] = "gemini-3.5-flash-high",
        [1187] = "gemini-3.5-flash-extra-low",
        [1196] = "gemini-3.6-flash",
        [1266] = "gemini-3.6-flash",
        [1298] = "gemini-3.7-flash-high",
        [1299] = "gemini-3.7-flash-medium",
        [1300] = "gemini-3.7-flash-low",
        [1301] = "gemini-3.7-flash-tiered",
        [1318] = "gemini-3.8-flash-high",
        [1319] = "gemini-3.8-flash-medium",
        [1320] = "gemini-3.8-flash-low",
        [1322] = "gemini-3.8-flash-tiered",
        [1402] = "claude-opus-5-5",
        [1417] = "gemini-4-argon",
        [1418] = "gemini-4-argon",
        [1419] = "gemini-4-argon",
        [1427] = "gemini-4-carbon",
        [1437] = "gemini-4-carbon",
        [1525] = "gemini-4-hydrogen",
        [1526] = "gemini-4-hydrogen",
        [1527] = "gemini-4-hydrogen",
        [1532] = "gemini-4-neon",
        [1533] = "gemini-4-neon",
        [1537] = "gemini-pro-orchestrator-neon",
        [1667] = "gemini-pro-orchestrator",
        [1669] = "gemini-4-hydrogen-orchestrator",
    };

    private static readonly HashSet<string> FirstPartyProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "anthropic", "deepseek", "gemini", "meta", "mistral", "openai", "xai",
    };

    private static readonly HashSet<string> UnpriceableModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "<synthetic>", "synthetic", "opus", "sonnet", "haiku", "fable",
    };

    [GeneratedRegex(@"-(?:extra-low|low|medium|high|tiered|control|thinking|agent|orchestrator|trial|n|r)$", RegexOptions.CultureInvariant)]
    private static partial Regex EffortSuffixRegex();

    [GeneratedRegex(@"^gemini-3-flash-(?:agent(?:-[ab])?|[ab])$", RegexOptions.CultureInvariant)]
    private static partial Regex Gemini3FlashAgentRegex();

    [GeneratedRegex(@"\s*\(([^)]*)\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingParenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^claude-(\d+(?:\.\d+)?)-(sonnet|opus|haiku)", RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeReorderRegex();

    [GeneratedRegex(@"^(?:gemini-\d|claude-(?:sonnet|opus|haiku)-\d|gpt-)", RegexOptions.CultureInvariant)]
    private static partial Regex ConcreteModelRegex();

    [GeneratedRegex(@"^model[_-]", RegexOptions.CultureInvariant)]
    private static partial Regex GenericModelPrefixRegex();

    [GeneratedRegex(@"^input_cost_per_token_above_(\d{1,7})k_tokens(?:_priority|_ultrafast)?$", RegexOptions.CultureInvariant)]
    private static partial Regex ContextTierInputKeyRegex();

    private readonly string _t3UserDataDir;
    private readonly string _ratesCachePath;
    private readonly HttpClient? _httpClient;
    private readonly SafeLogger? _logger;
    private readonly Func<DateTimeOffset> _nowProvider;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, CachedDbEntry> _dbCache = new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, ModelRate>? _rates;
    private DateTimeOffset? _ratesUpdatedAt;
    private string _pricingSource = "内置兜底价目表";

    public UsageStatsService(
        AppPaths paths,
        SafeLogger? logger = null,
        string? t3UserDataDir = null,
        HttpClient? httpClient = null,
        Func<DateTimeOffset>? nowProvider = null)
    {
        _logger = logger;
        _t3UserDataDir = t3UserDataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3", "userdata");
        _ratesCachePath = Path.Combine(paths.RootDirectory, "usage-model-rates.json");
        _httpClient = httpClient;
        _nowProvider = nowProvider ?? (() => DateTimeOffset.Now);
    }

    public async Task<UsageStatsReport> ComputeReportAsync(
        UsageTimeRange range,
        string? filterEmail = null,
        bool forceRefreshRates = false,
        CancellationToken cancellationToken = default)
    {
        var rates = await EnsureRatesAsync(forceRefreshRates, cancellationToken);
        return await Task.Run(() => ComputeReportCore(range, filterEmail, rates, cancellationToken), cancellationToken);
    }

    public async Task<Dictionary<string, AccountQuotaValueEstimate>> RecalculateQuotaValuesAsync(
        StateStore store,
        CancellationToken cancellationToken = default)
    {
        var rates = await EnsureRatesAsync(forceRefresh: false, cancellationToken);
        var accounts = store.ListAccounts();
        var estimates = await Task.Run(() =>
        {
            var warnings = new List<string>();
            var (deduped, _, _) = ScanDeduplicatedRecords(warnings, cancellationToken);
            var eventsByAccount = new Dictionary<string, List<UsageCostEvent>>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in deduped)
            {
                var rateModel = AntigravityRateModel(g.Model);
                var priced = PriceUsage(rates, g.Model, rateModel, g.UncachedInput, g.CachedInput, g.CacheCreation, g.Output);
                if (priced is null) continue;
                var totalCost = priced.Input + priced.CacheRead + priced.CacheWrite + priced.Output;
                if (totalCost <= 0) continue;
                var is3p = IsThirdPartyModel(g.Model, rateModel);
                if (!eventsByAccount.TryGetValue(g.AccountKey, out var list))
                {
                    list = [];
                    eventsByAccount[g.AccountKey] = list;
                }
                list.Add(new UsageCostEvent(g.TimestampMs, is3p, totalCost));
            }
            return ComputeQuotaValueEstimates(accounts, eventsByAccount, _nowProvider());
        }, cancellationToken);

        if (estimates.Count > 0)
        {
            store.Mutate(doc =>
            {
                foreach (var acc in doc.Accounts)
                {
                    if (estimates.TryGetValue(acc.Email, out var est))
                        acc.QuotaValue = est;
                }
            });
        }
        return estimates;
    }

    private static bool IsThirdPartyModel(string model, string rateModel)
    {
        var m = (string.IsNullOrEmpty(model) ? rateModel : model).Trim().ToLowerInvariant();
        return m.StartsWith("claude", StringComparison.Ordinal) || m.StartsWith("gpt", StringComparison.Ordinal);
    }

    private static string NormalizePlanTierKey(string? planTier)
    {
        if (string.IsNullOrWhiteSpace(planTier)) return "Pro";
        var s = planTier.Trim().ToLowerInvariant();
        if (s.Contains("ultra")) return "Ultra";
        if (s.Contains("enterprise") || s.Contains("team") || s.Contains("business")) return "Enterprise";
        if (s.Contains("pro") || s.Contains("plus") || s.Contains("standard")) return "Pro";
        if (s.Contains("free") || s.Contains("starter") || s.Contains("basic")) return "Free";
        return "Pro";
    }

    private static double GetTierPriorFullUsd(string tierKey, string bucketKey) => (tierKey, bucketKey) switch
    {
        ("Free", "gemini-5h") => 4.0,
        ("Free", "gemini-weekly") => 16.0,
        ("Free", "3p-5h") => 1.0,
        ("Free", "3p-weekly") => 2.0,
        ("Ultra", "gemini-5h") => 125.0,
        ("Ultra", "gemini-weekly") => 525.0,
        ("Ultra", "3p-5h") => 25.0,
        ("Ultra", "3p-weekly") => 25.0,
        ("Enterprise", "gemini-5h") => 50.0,
        ("Enterprise", "gemini-weekly") => 210.0,
        ("Enterprise", "3p-5h") => 10.0,
        ("Enterprise", "3p-weekly") => 10.0,
        (_, "gemini-5h") => 25.0,
        (_, "gemini-weekly") => 105.0,
        (_, "3p-5h") => 5.0,
        (_, "3p-weekly") => 5.0,
        _ => 25.0,
    };

    private static double WeightedMedian(List<(double Value, double Weight)> items)
    {
        items.Sort((a, b) => a.Value.CompareTo(b.Value));
        var totalW = items.Sum(i => i.Weight);
        if (totalW <= 0) return items[items.Count / 2].Value;
        var half = totalW * 0.5;
        double acc = 0;
        foreach (var item in items)
        {
            acc += item.Weight;
            if (acc >= half) return item.Value;
        }
        return items[^1].Value;
    }

    internal static Dictionary<string, AccountQuotaValueEstimate> ComputeQuotaValueEstimates(
        IReadOnlyList<AccountEntry> accounts,
        IReadOnlyDictionary<string, List<UsageCostEvent>> eventsByAccount,
        DateTimeOffset now)
    {
        var results = new Dictionary<string, AccountQuotaValueEstimate>(StringComparer.OrdinalIgnoreCase);
        var calByEmail = new Dictionary<string, Dictionary<string, BucketCapacitySample>>(StringComparer.OrdinalIgnoreCase);
        var tierByEmail = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nowIso = now.ToUniversalTime().ToString("O");

        var trackedBuckets = new (string Key, bool IsThirdParty, TimeSpan Window)[]
        {
            ("gemini-5h", false, TimeSpan.FromHours(5)),
            ("gemini-weekly", false, TimeSpan.FromDays(7)),
            ("3p-5h", true, TimeSpan.FromHours(5)),
            ("3p-weekly", true, TimeSpan.FromDays(7)),
        };

        // Pass 1: Clone persisted calibrations (pruning >30d stale entries) and calibrate from current quota windows.
        foreach (var acc in accounts)
        {
            var cals = new Dictionary<string, BucketCapacitySample>(StringComparer.Ordinal);
            if (acc.QuotaValue?.Calibrations is not null)
            {
                foreach (var (bk, sample) in acc.QuotaValue.Calibrations)
                {
                    if (sample.TotalWeight <= 0 || sample.EffectiveFullUsd <= 0) continue;
                    if (DateTimeOffset.TryParse(sample.UpdatedAt, out var upd) && (now - upd) > TimeSpan.FromDays(30))
                        continue;
                    cals[bk] = new BucketCapacitySample
                    {
                        PriorFullUsd = sample.PriorFullUsd,
                        PriorWeight = sample.PriorWeight,
                        LastResetTime = sample.LastResetTime,
                        LastWindowUsd = sample.LastWindowUsd,
                        LastWindowWeight = sample.LastWindowWeight,
                        UpdatedAt = sample.UpdatedAt,
                    };
                }
            }
            calByEmail[acc.Email] = cals;
            tierByEmail[acc.Email] = NormalizePlanTierKey(acc.Snapshot?.PlanTier);

            if (acc.Snapshot is null || acc.Snapshot.Quota.Count == 0) continue;
            if (!DateTimeOffset.TryParse(acc.Snapshot.CapturedAt, out var capturedAt)) continue;
            if (!eventsByAccount.TryGetValue(acc.Email, out var events) || events.Count == 0) continue;

            var capturedMs = capturedAt.ToUnixTimeMilliseconds();
            foreach (var (bucketKey, is3p, windowLen) in trackedBuckets)
            {
                if (!acc.Snapshot.Quota.TryGetValue(bucketKey, out var bucket)) continue;
                if (!bucket.RemainingFraction.HasValue || string.IsNullOrWhiteSpace(bucket.ResetTime)) continue;
                if (!DateTimeOffset.TryParse(bucket.ResetTime, out var resetAt) || resetAt.Year < 2000) continue;
                if (resetAt < capturedAt - TimeSpan.FromMinutes(5) || resetAt > capturedAt + windowLen + TimeSpan.FromMinutes(30))
                    continue;

                var usedFraction = 1.0 - Math.Clamp(bucket.RemainingFraction.Value, 0.0, 1.0);
                if (usedFraction < 0.02) continue;

                var startMs = (resetAt - windowLen).ToUnixTimeMilliseconds();
                double windowCost = 0;
                foreach (var ev in events)
                {
                    if (ev.IsThirdParty != is3p) continue;
                    if (ev.TimestampMs < startMs || ev.TimestampMs > capturedMs) continue;
                    windowCost += ev.CostUsd;
                }
                if (windowCost < 0.20) continue;

                var impliedFull = windowCost / usedFraction;
                if (!double.IsFinite(impliedFull) || impliedFull < 0.50 || impliedFull > 10_000.0) continue;

                var w = Math.Clamp(usedFraction, 0.02, 1.0);
                var resetIso = resetAt.ToUniversalTime().ToString("O");
                if (!cals.TryGetValue(bucketKey, out var cur))
                {
                    cals[bucketKey] = new BucketCapacitySample
                    {
                        PriorFullUsd = 0,
                        PriorWeight = 0,
                        LastResetTime = resetIso,
                        LastWindowUsd = impliedFull,
                        LastWindowWeight = w,
                        UpdatedAt = nowIso,
                    };
                }
                else
                {
                    var sameWindow = DateTimeOffset.TryParse(cur.LastResetTime, out var prevReset) &&
                                     Math.Abs((resetAt - prevReset).TotalMinutes) <= 15.0;
                    if (!sameWindow && cur.LastWindowWeight > 0)
                    {
                        var combinedW = cur.PriorWeight + cur.LastWindowWeight;
                        var combinedFull = combinedW > 0
                            ? (cur.PriorFullUsd * cur.PriorWeight + cur.LastWindowUsd * cur.LastWindowWeight) / combinedW
                            : cur.LastWindowUsd;
                        cur.PriorFullUsd = combinedFull;
                        cur.PriorWeight = Math.Min(3.0, combinedW);
                    }
                    cur.LastResetTime = resetIso;
                    cur.LastWindowUsd = impliedFull;
                    cur.LastWindowWeight = w;
                    cur.UpdatedAt = nowIso;
                }
            }
        }

        // Pass 2: Build same-tier peer medians & observed gemini weekly/5h ratio.
        var peerSamples = new Dictionary<(string Tier, string Bucket), List<(double Value, double Weight)>>();
        var geminiRatios = new List<(double Value, double Weight)>();

        foreach (var acc in accounts)
        {
            var tier = tierByEmail[acc.Email];
            var cals = calByEmail[acc.Email];
            foreach (var (bk, sample) in cals)
            {
                if (sample.TotalWeight < 0.02 || sample.EffectiveFullUsd <= 0) continue;
                var key = (tier, bk);
                if (!peerSamples.TryGetValue(key, out var list))
                {
                    list = [];
                    peerSamples[key] = list;
                }
                list.Add((sample.EffectiveFullUsd, sample.TotalWeight));
            }
            if (cals.TryGetValue("gemini-5h", out var g5) && cals.TryGetValue("gemini-weekly", out var gw) &&
                g5.TotalWeight >= 0.02 && gw.TotalWeight >= 0.02 && g5.EffectiveFullUsd > 0)
            {
                var ratio = gw.EffectiveFullUsd / g5.EffectiveFullUsd;
                if (ratio is >= 1.5 and <= 10.0)
                    geminiRatios.Add((ratio, Math.Min(g5.TotalWeight, gw.TotalWeight)));
            }
        }

        var peerMedians = new Dictionary<(string Tier, string Bucket), double>();
        foreach (var (key, list) in peerSamples)
            peerMedians[key] = WeightedMedian(list);
        var geminiWeeklyRatio = geminiRatios.Count > 0 ? Math.Clamp(WeightedMedian(geminiRatios), 2.0, 8.0) : 4.0;

        // Pass 3: Compute available & full 5h / 1w USD estimates for every account with a quota snapshot.
        foreach (var acc in accounts)
        {
            if (acc.Snapshot is null || acc.Snapshot.Quota.Count == 0) continue;
            var quota = acc.Snapshot.Quota;
            var tier = tierByEmail[acc.Email];
            var cals = calByEmail[acc.Email];

            (double Full, int Rank) ResolveDirect(string bucketKey)
            {
                if (cals.TryGetValue(bucketKey, out var selfSample) && selfSample.TotalWeight >= 0.02 && selfSample.EffectiveFullUsd > 0)
                    return (selfSample.EffectiveFullUsd, 1);
                if (peerMedians.TryGetValue((tier, bucketKey), out var peerVal) && peerVal > 0)
                    return (peerVal, 2);
                return (0, 9);
            }

            (double Full5h, double Full1w, int BestRank) ResolvePool(string key5h, string key1w, bool is3p)
            {
                var (d5, r5) = ResolveDirect(key5h);
                var (dw, rw) = ResolveDirect(key1w);

                if (d5 <= 0 && dw > 0)
                {
                    d5 = is3p ? dw : dw / geminiWeeklyRatio;
                    r5 = rw;
                }
                else if (dw <= 0 && d5 > 0)
                {
                    dw = is3p ? d5 : d5 * geminiWeeklyRatio;
                    rw = r5;
                }

                if (d5 <= 0) { d5 = GetTierPriorFullUsd(tier, key5h); r5 = 4; }
                if (dw <= 0) { dw = GetTierPriorFullUsd(tier, key1w); rw = 4; }
                if (d5 > dw) d5 = dw;
                return (d5, dw, Math.Min(r5, rw));
            }

            (double Avail5h, double Avail1w, double Full5h, double Full1w, int Rank) ComputePool(string key5h, string key1w, bool is3p)
            {
                var has5h = quota.TryGetValue(key5h, out var b5) && b5.RemainingFraction.HasValue;
                var has1w = quota.TryGetValue(key1w, out var bw) && bw.RemainingFraction.HasValue;
                if (!has5h && !has1w) return (0, 0, 0, 0, 9);

                var (full5h, full1w, rank) = ResolvePool(key5h, key1w, is3p);
                var rem1w = has1w ? Math.Clamp(bw!.RemainingFraction!.Value, 0.0, 1.0) : 1.0;
                var rem5h = has5h ? Math.Clamp(b5!.RemainingFraction!.Value, 0.0, 1.0) : 1.0;

                var avail1w = has1w ? full1w * rem1w : full5h * rem5h;
                var avail5h = has5h ? full5h * rem5h : full5h;
                if (has1w && avail5h > avail1w) avail5h = avail1w;

                return (avail5h, avail1w, full5h, full1w, rank);
            }

            var gem = ComputePool("gemini-5h", "gemini-weekly", is3p: false);
            var tp = ComputePool("3p-5h", "3p-weekly", is3p: true);
            var bestRank = Math.Min(gem.Rank, tp.Rank);
            if (bestRank >= 9) continue;

            var source = bestRank switch
            {
                1 => "self",
                2 => "tier_peer",
                _ => "tier_prior",
            };

            results[acc.Email] = new AccountQuotaValueEstimate
            {
                Available5hUsd = Math.Round(gem.Avail5h + tp.Avail5h, 2),
                AvailableWeeklyUsd = Math.Round(gem.Avail1w + tp.Avail1w, 2),
                Full5hUsd = Math.Round(gem.Full5h + tp.Full5h, 2),
                FullWeeklyUsd = Math.Round(gem.Full1w + tp.Full1w, 2),
                GeminiAvailable5hUsd = Math.Round(gem.Avail5h, 2),
                GeminiAvailableWeeklyUsd = Math.Round(gem.Avail1w, 2),
                ThirdPartyAvailable5hUsd = Math.Round(tp.Avail5h, 2),
                ThirdPartyAvailableWeeklyUsd = Math.Round(tp.Avail1w, 2),
                Source = source,
                ComputedAt = nowIso,
                Calibrations = cals,
            };
        }

        return results;
    }

    public static string AntigravityRateModel(string model)
    {
        var baseName = EffortSuffixRegex().Replace(model, string.Empty);
        if (Gemini3FlashAgentRegex().IsMatch(model)) return "gemini-3.5-flash";
        if (model == "gemini-3.7-flash-safety-le") return "gemini-3.7-flash";
        if (model == "gemini-pro-orchestrator-neon") return "gemini-4-neon";
        if (model == "gemini-pro-orchestrator-g1-pro") return "gemini-4-argon";
        if (model == "gemini-pro-orchestrator") return "gemini-4-carbon";
        if (baseName == "gemini-3-flash") return "gemini-3-flash-preview";
        return baseName;
    }

    private (List<DedupGroup> Records, int ScannedInstances, int ScannedDatabases) ScanDeduplicatedRecords(
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var providersDir = Path.Combine(_t3UserDataDir, "providers", "antigravity");
        var t3Labels = LoadT3InstanceLabels();

        var instances = new List<(string AccountKey, string DisplayName, string ConversationsDir)>();
        if (Directory.Exists(providersDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(providersDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var acpDir = Path.Combine(dir, "antigravity-acp");
                var convDir = Path.Combine(acpDir, "conversations");
                if (!Directory.Exists(convDir)) continue;

                var dirHash = Path.GetFileName(dir);
                var email = ReadInstanceEmail(Path.Combine(acpDir, "antigravity-oauth-token-unified"))
                            ?? ReadInstanceEmail(Path.Combine(acpDir, "antigravity-oauth-token"));
                string accountKey;
                string displayName;
                if (!string.IsNullOrEmpty(email))
                {
                    accountKey = email;
                    displayName = email;
                }
                else if (t3Labels.TryGetValue(dirHash, out var lbl) && !string.IsNullOrWhiteSpace(lbl))
                {
                    accountKey = $"t3:{dirHash}";
                    displayName = $"T3 实例 · {lbl}";
                }
                else
                {
                    var shortHash = dirHash.Length > 8 ? dirHash[..8] : dirHash;
                    accountKey = $"t3:{dirHash}";
                    displayName = $"T3 实例 · {shortHash}";
                }
                instances.Add((accountKey, displayName, convDir));
            }
        }

        // Scan all conversation databases with fingerprint caching (excluding .gemini/antigravity-cli by design).
        var globalModels = new Dictionary<int, string?>();
        var pending = new List<(string AccountKey, string DisplayName, DbScanData Data)>();
        var visitedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scannedDbs = 0;

        foreach (var (accountKey, displayName, convDir) in instances)
        {
            IEnumerable<string> dbFiles;
            try
            {
                dbFiles = Directory.EnumerateFiles(convDir, "*.db", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                warnings.Add($"读取目录失败：{ex.Message}");
                continue;
            }

            foreach (var dbPath in dbFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var canonical = Path.GetFullPath(dbPath);
                if (!visitedPaths.Add(canonical)) continue;

                var data = ReadDatabaseCached(canonical, warnings);
                if (data is null) continue;
                scannedDbs++;
                foreach (var (mid, mname) in data.Models)
                    RememberModel(globalModels, mid, mname);
                pending.Add((accountKey, displayName, data));
            }
        }

        lock (_cacheLock)
        {
            foreach (var stale in _dbCache.Keys.Where(k => !visitedPaths.Contains(k)).ToList())
                _dbCache.Remove(stale);
        }

        // Union-Find deduplication across steps & gen_metadata (mirroring T3 Code's antigravityUsageReader.ts).
        var groups = new List<DedupGroup>();
        var identities = new Dictionary<string, int>(StringComparer.Ordinal);

        int Find(int i)
        {
            var r = i;
            while (groups[r].Parent != r) r = groups[r].Parent;
            while (i != r)
            {
                var p = groups[i].Parent;
                groups[i].Parent = r;
                i = p;
            }
            return r;
        }

        void Merge(int left, int right)
        {
            var a = Find(left);
            var b = Find(right);
            if (a == b) return;
            if (groups[a].Size < groups[b].Size) (a, b) = (b, a);
            var t = groups[a];
            var s = groups[b];
            var first = t.Owner < s.Owner ? t : s;
            var bestModel = s.ModelQuality == t.ModelQuality ? first : (s.ModelQuality > t.ModelQuality ? s : t);
            var bestTime = s.TsQuality == t.TsQuality ? first : (s.TsQuality > t.TsQuality ? s : t);
            t.Model = bestModel.Model;
            t.ModelQuality = bestModel.ModelQuality;
            t.TimestampMs = bestTime.TimestampMs;
            t.TsQuality = bestTime.TsQuality;
            t.SessionId = first.SessionId;
            t.AccountKey = first.AccountKey;
            t.DisplayName = first.DisplayName;
            t.Owner = first.Owner;
            t.UncachedInput = Math.Max(t.UncachedInput, s.UncachedInput);
            t.CachedInput = Math.Max(t.CachedInput, s.CachedInput);
            t.CacheCreation = Math.Max(t.CacheCreation, s.CacheCreation);
            t.Output = Math.Max(t.Output, s.Output);
            t.Reasoning = Math.Max(t.Reasoning, s.Reasoning);
            t.Size += s.Size;
            s.Parent = a;
        }

        foreach (var (accountKey, displayName, data) in pending)
        {
            foreach (var c in data.Candidates)
            {
                var hasLearned = globalModels.TryGetValue(c.ModelId, out var learned);
                string? fallback = (hasLearned && learned is null)
                    ? null
                    : (FallbackModelIds.TryGetValue(c.ModelId, out var fb) ? fb : null);
                var model = (c.ModelQuality == 4 ? c.Model : "")
                    is { Length: > 0 } concrete ? concrete
                    : !string.IsNullOrEmpty(learned) ? learned!
                    : !string.IsNullOrEmpty(fallback) ? fallback!
                    : !string.IsNullOrEmpty(c.Model) ? c.Model
                    : (c.ModelId > 0 ? $"antigravity-model-{c.ModelId}" : "antigravity-unknown");
                var mq = c.ModelQuality == 4 ? 4 : (!string.IsNullOrEmpty(learned) ? 3 : (!string.IsNullOrEmpty(fallback) ? 2 : c.ModelQuality));

                var idx = groups.Count;
                groups.Add(new DedupGroup
                {
                    Parent = idx,
                    Size = 1,
                    Owner = idx,
                    AccountKey = accountKey,
                    DisplayName = displayName,
                    SessionId = c.SessionId,
                    TimestampMs = c.TimestampMs,
                    Model = model,
                    ModelQuality = mq,
                    TsQuality = c.TsQuality,
                    UncachedInput = c.UncachedInput,
                    CachedInput = c.CachedInput,
                    CacheCreation = c.CacheCreation,
                    Output = c.Output,
                    Reasoning = c.Reasoning,
                });
                foreach (var k in c.Keys)
                {
                    if (identities.TryGetValue(k, out var existing))
                        Merge(idx, existing);
                    identities[k] = idx;
                }
            }
        }

        var roots = new List<DedupGroup>(groups.Count);
        for (var i = 0; i < groups.Count; i++)
        {
            if (groups[i].Parent == i) roots.Add(groups[i]);
        }
        return (roots, instances.Count, scannedDbs);
    }

    private UsageStatsReport ComputeReportCore(
        UsageTimeRange range,
        string? filterEmail,
        Dictionary<string, ModelRate> rates,
        CancellationToken cancellationToken)
    {
        var normalizedFilter = string.IsNullOrWhiteSpace(filterEmail) ? null : filterEmail.Trim().ToLowerInvariant();
        var warnings = new List<string>();
        var (deduped, scannedInstances, scannedDbs) = ScanDeduplicatedRecords(warnings, cancellationToken);

        // Compute date window bounds in local time.
        var nowLocal = _nowProvider().ToLocalTime();
        var today = DateOnly.FromDateTime(nowLocal.DateTime);
        DateOnly? sinceDate = range switch
        {
            UsageTimeRange.Today => today,
            UsageTimeRange.Last7Days => today.AddDays(-6),
            UsageTimeRange.Last30Days => today.AddDays(-29),
            _ => null,
        };
        var untilDate = today;

        long totalUncached = 0, totalCached = 0, totalCacheCreate = 0, totalOutput = 0, totalReasoning = 0;
        double totalCost = 0, inputCost = 0, cacheReadCost = 0, cacheWriteCost = 0, outputCost = 0, cacheSavings = 0;
        var allSessions = new HashSet<string>(StringComparer.Ordinal);
        var recordCount = 0;
        var unpricedRecords = 0;

        var dailyMap = new Dictionary<DateOnly, MutableDay>();
        var accountMap = new Dictionary<string, MutableAccount>(StringComparer.OrdinalIgnoreCase);
        var modelMap = new Dictionary<string, MutableModel>(StringComparer.OrdinalIgnoreCase);
        DateOnly? earliestMatchedDay = null;

        foreach (var g in deduped)
        {
            if (normalizedFilter is not null && !g.AccountKey.Equals(normalizedFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            var localDt = DateTimeOffset.FromUnixTimeMilliseconds(g.TimestampMs).ToLocalTime();
            var day = DateOnly.FromDateTime(localDt.DateTime);
            if (sinceDate.HasValue && day < sinceDate.Value) continue;
            if (day > untilDate) continue;

            if (earliestMatchedDay is null || day < earliestMatchedDay.Value)
                earliestMatchedDay = day;

            var rateModel = AntigravityRateModel(g.Model);
            var priced = PriceUsage(rates, g.Model, rateModel, g.UncachedInput, g.CachedInput, g.CacheCreation, g.Output);
            var cIn = priced?.Input ?? 0;
            var cCr = priced?.CacheRead ?? 0;
            var cCw = priced?.CacheWrite ?? 0;
            var cOut = priced?.Output ?? 0;
            var sav = priced?.CacheSavings ?? 0;
            var cost = cIn + cCr + cCw + cOut;

            recordCount++;
            if (priced is null) unpricedRecords++;
            allSessions.Add(g.SessionId);

            totalUncached += g.UncachedInput;
            totalCached += g.CachedInput;
            totalCacheCreate += g.CacheCreation;
            totalOutput += g.Output;
            totalReasoning += g.Reasoning;
            totalCost += cost;
            inputCost += cIn;
            cacheReadCost += cCr;
            cacheWriteCost += cCw;
            outputCost += cOut;
            cacheSavings += sav;

            var tokSum = g.UncachedInput + g.CachedInput + g.CacheCreation + g.Output;

            if (!dailyMap.TryGetValue(day, out var md))
            {
                md = new MutableDay();
                dailyMap[day] = md;
            }
            md.CostUsd += cost;
            md.Tokens += tokSum;
            md.Sessions.Add(g.SessionId);

            if (!accountMap.TryGetValue(g.AccountKey, out var ma))
            {
                ma = new MutableAccount(g.AccountKey, g.DisplayName);
                accountMap[g.AccountKey] = ma;
            }
            ma.Sessions.Add(g.SessionId);
            ma.Uncached += g.UncachedInput;
            ma.Cached += g.CachedInput;
            ma.CacheCreate += g.CacheCreation;
            ma.Output += g.Output;
            ma.Reasoning += g.Reasoning;
            ma.CostUsd += cost;
            ma.CacheSavingsUsd += sav;
            ma.ModelTokens[g.Model] = ma.ModelTokens.GetValueOrDefault(g.Model) + tokSum;

            if (!modelMap.TryGetValue(g.Model, out var mm))
            {
                mm = new MutableModel(g.Model, rateModel);
                modelMap[g.Model] = mm;
            }
            mm.Sessions.Add(g.SessionId);
            mm.Uncached += g.UncachedInput;
            mm.Cached += g.CachedInput;
            mm.CacheCreate += g.CacheCreation;
            mm.Output += g.Output;
            mm.Reasoning += g.Reasoning;
            mm.CostUsd += cost;
            mm.CacheSavingsUsd += sav;
            if (priced is null) mm.IsUnpriced = true;
        }

        // Build continuous daily chart series.
        var seriesStart = sinceDate ?? earliestMatchedDay ?? today.AddDays(-6);
        // Cap AllTime chart span cleanly if huge (keep last 90 days if > 90 days, or all days if <= 90)
        if (range == UsageTimeRange.AllTime && untilDate.DayNumber - seriesStart.DayNumber > 90)
            seriesStart = untilDate.AddDays(-89);
        var dailySeries = new List<DailyUsagePoint>();
        for (var d = seriesStart; d <= untilDate; d = d.AddDays(1))
        {
            if (dailyMap.TryGetValue(d, out var md))
                dailySeries.Add(new DailyUsagePoint(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), d.ToString("MM/dd", CultureInfo.InvariantCulture), md.CostUsd, md.Tokens, md.Sessions.Count));
            else
                dailySeries.Add(new DailyUsagePoint(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), d.ToString("MM/dd", CultureInfo.InvariantCulture), 0, 0, 0));
        }

        var grandTokens = totalUncached + totalCached + totalCacheCreate + totalOutput;
        var byAccount = accountMap.Values
            .OrderByDescending(a => a.CostUsd)
            .ThenByDescending(a => a.TotalTokens)
            .Select(a =>
            {
                var share = totalCost > 0
                    ? (a.CostUsd / totalCost) * 100.0
                    : (grandTokens > 0 ? (double)a.TotalTokens / grandTokens * 100.0 : 0.0);
                var primaryModel = a.ModelTokens.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault() ?? "";
                return new AccountUsageSummary(
                    a.AccountKey,
                    a.DisplayName,
                    a.Sessions.Count,
                    new UsageTokenTotals(a.Uncached, a.Cached, a.CacheCreate, a.Output, a.Reasoning),
                    a.CostUsd,
                    a.CacheSavingsUsd,
                    share,
                    primaryModel);
            })
            .ToList();

        var byModel = modelMap.Values
            .OrderByDescending(m => m.CostUsd)
            .ThenByDescending(m => m.TotalTokens)
            .Select(m =>
            {
                var share = totalCost > 0
                    ? (m.CostUsd / totalCost) * 100.0
                    : (grandTokens > 0 ? (double)m.TotalTokens / grandTokens * 100.0 : 0.0);
                return new ModelUsageSummary(
                    m.Model,
                    m.RateModel,
                    m.Sessions.Count,
                    new UsageTokenTotals(m.Uncached, m.Cached, m.CacheCreate, m.Output, m.Reasoning),
                    m.CostUsd,
                    m.CacheSavingsUsd,
                    share,
                    m.IsUnpriced);
            })
            .ToList();

        return new UsageStatsReport(
            range,
            normalizedFilter,
            seriesStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            untilDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            allSessions.Count,
            recordCount,
            unpricedRecords,
            new UsageTokenTotals(totalUncached, totalCached, totalCacheCreate, totalOutput, totalReasoning),
            totalCost,
            inputCost,
            cacheReadCost,
            cacheWriteCost,
            outputCost,
            cacheSavings,
            dailySeries,
            byAccount,
            byModel,
            scannedDbs,
            scannedInstances,
            _pricingSource,
            _ratesUpdatedAt,
            warnings);
    }

    // ---- T3 Instance Metadata (reads ONLY non-secret email / label) ----

    private Dictionary<string, string> LoadT3InstanceLabels()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var settingsPath = Path.Combine(_t3UserDataDir, "settings.json");
        if (!File.Exists(settingsPath)) return map;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("providerInstances", out var pi) && pi.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in pi.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    var label = TryReadString(prop.Value, "label") ?? TryReadString(prop.Value, "name") ?? prop.Name;
                    var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prop.Name))).ToLowerInvariant();
                    map[hashHex] = label;
                }
            }
        }
        catch { }
        return map;
    }

    internal static string? ReadInstanceEmail(string tokenFilePath)
    {
        if (!File.Exists(tokenFilePath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(tokenFilePath, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var direct = TryReadString(root, "id_token_email")
                ?? TryReadString(root, "email")
                ?? TryReadString(root, "user_email");
            if (!string.IsNullOrWhiteSpace(direct) && direct.Contains('@'))
                return direct.Trim().ToLowerInvariant();

            // Fallback: decode JWT id_token payload claim "email" if present.
            string? idToken = null;
            if (root.TryGetProperty("token", out var tok) && tok.ValueKind == JsonValueKind.Object)
                idToken = TryReadString(tok, "id_token");
            idToken ??= TryReadString(root, "id_token");
            if (!string.IsNullOrWhiteSpace(idToken))
            {
                var parts = idToken.Split('.');
                if (parts.Length >= 2)
                {
                    var payload = parts[1].Replace('-', '+').Replace('_', '/');
                    var pad = (4 - payload.Length % 4) % 4;
                    if (pad > 0) payload += new string('=', pad);
                    var bytes = Convert.FromBase64String(payload);
                    using var claims = JsonDocument.Parse(bytes);
                    var jwtEmail = TryReadString(claims.RootElement, "email");
                    if (!string.IsNullOrWhiteSpace(jwtEmail) && jwtEmail.Contains('@'))
                        return jwtEmail.Trim().ToLowerInvariant();
                }
            }
        }
        catch { }
        return null;
    }

    private static string? TryReadString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    // ---- LiteLLM Pricing Table Loader & Calculator ----

    private async Task<Dictionary<string, ModelRate>> EnsureRatesAsync(bool forceRefresh, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!forceRefresh && _rates is { Count: > 0 } && _ratesUpdatedAt.HasValue && (now - _ratesUpdatedAt.Value) < RatesTtl)
            return _rates;

        // 1. Try AgyTools' own cached LiteLLM rates file if fresh.
        if (!forceRefresh && TryLoadSavedRates(_ratesCachePath, out var savedRates, out var savedAt))
        {
            if (savedAt.HasValue && (now - savedAt.Value) < RatesTtl)
            {
                _rates = savedRates;
                _ratesUpdatedAt = savedAt;
                _pricingSource = "LiteLLM 缓存";
                return _rates;
            }
        }

        // 2. Try T3 Code's already-cached LiteLLM rates file if fresh (avoids redundant 4MB download when T3 Code is running!).
        var t3RatesPath = Path.Combine(_t3UserDataDir, "usage-model-rates.json");
        if (!forceRefresh && TryLoadSavedRates(t3RatesPath, out var t3Rates, out var t3At))
        {
            if (t3At.HasValue && (now - t3At.Value) < RatesTtl)
            {
                _rates = t3Rates;
                _ratesUpdatedAt = t3At;
                _pricingSource = "LiteLLM (本地同步)";
                return _rates;
            }
        }

        // 3. Try fetching latest LiteLLM JSON over HTTP (if HTTP client is available).
        if (_httpClient is not null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(12));
                using var resp = await _httpClient.GetAsync(LiteLlmRatesUrl, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var raw = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = JsonDocument.Parse(raw);
                    var parsed = ParseRateTable(doc.RootElement);
                    if (parsed.Count > 0)
                    {
                        _rates = parsed;
                        _ratesUpdatedAt = now;
                        _pricingSource = "LiteLLM 在线价目表";
                        try
                        {
                            var wrapper = JsonSerializer.Serialize(new
                            {
                                fetchedAtMs = now.ToUnixTimeMilliseconds(),
                                document = doc.RootElement,
                            });
                            AtomicFiles.WriteTextAtomic(_ratesCachePath, wrapper);
                        }
                        catch { }
                        return _rates;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn($"LiteLLM rates fetch skipped: {ex.Message}");
            }
        }

        // 4. Fallback to stale local cache (AgyTools or T3 Code) before built-in table.
        if (TryLoadSavedRates(_ratesCachePath, out var staleOwn, out var staleOwnAt) && staleOwn.Count > 0)
        {
            _rates = staleOwn;
            _ratesUpdatedAt = staleOwnAt;
            _pricingSource = "LiteLLM 离线缓存";
            return _rates;
        }
        if (TryLoadSavedRates(t3RatesPath, out var staleT3, out var staleT3At) && staleT3.Count > 0)
        {
            _rates = staleT3;
            _ratesUpdatedAt = staleT3At;
            _pricingSource = "LiteLLM 本地缓存";
            return _rates;
        }

        _rates = CreateBuiltinFallbackRates();
        _ratesUpdatedAt = null;
        _pricingSource = "内置参考价目表";
        return _rates;
    }

    private static bool TryLoadSavedRates(string filePath, out Dictionary<string, ModelRate> rates, out DateTimeOffset? fetchedAt)
    {
        rates = [];
        fetchedAt = null;
        if (!File.Exists(filePath)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(filePath, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            JsonElement tableElement;
            if (root.TryGetProperty("document", out var nestedDoc) && nestedDoc.ValueKind == JsonValueKind.Object)
            {
                tableElement = nestedDoc;
                if (root.TryGetProperty("fetchedAtMs", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number && tsEl.TryGetInt64(out var ms))
                    fetchedAt = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
            else
            {
                tableElement = root;
                fetchedAt = File.GetLastWriteTimeUtc(filePath);
            }
            rates = ParseRateTable(tableElement);
            return rates.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public static Dictionary<string, ModelRate> ParseRateTable(JsonElement document)
    {
        var table = new Dictionary<string, ModelRate>(StringComparer.OrdinalIgnoreCase);
        if (document.ValueKind != JsonValueKind.Object) return table;

        foreach (var prop in document.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            var standard = ReadTokenRates(prop.Value, "", null, null);
            if (standard is null) continue;
            var key = prop.Name.Trim().ToLowerInvariant();
            if (key.Length == 0) continue;
            var tiers = ReadContextTiers(prop.Value, standard);
            table[key] = new ModelRate(standard, tiers);
        }

        // First-party bare aliases (e.g. gemini/gemini-4-neon -> gemini-4-neon)
        var aliases = new Dictionary<string, (ModelRate? Rate, bool FirstParty)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, rate) in table.ToList())
        {
            var slash = key.IndexOf('/');
            var alias = slash == -1
                ? (key.StartsWith("anthropic.", StringComparison.Ordinal) ? key["anthropic.".Length..] : key)
                : key[(key.LastIndexOf('/') + 1)..];
            if (alias.Length == 0 || alias == key || table.ContainsKey(alias)) continue;
            var firstParty = slash != -1 && FirstPartyProviders.Contains(key[..slash]);
            if (!aliases.TryGetValue(alias, out var held) || (firstParty && !held.FirstParty))
                aliases[alias] = (rate, firstParty);
        }
        foreach (var (alias, entry) in aliases)
        {
            if (entry.Rate is not null) table[alias] = entry.Rate;
        }
        return table;
    }

    private static TokenRates? ReadTokenRates(JsonElement entry, string suffix, TokenRates? standard, double? outputFallback)
    {
        var inp = ReadFiniteDouble(entry, "input_cost_per_token" + suffix);
        var outp = ReadFiniteDouble(entry, "output_cost_per_token" + suffix) ?? outputFallback;
        if (!inp.HasValue || !outp.HasValue) return null;

        double CacheRate(string name, Func<TokenRates, double> stdSelector, double fallback)
        {
            var v = ReadFiniteDouble(entry, name + suffix);
            if (v.HasValue) return v.Value;
            if (standard is not null && standard.InputPerToken > 0)
                return (stdSelector(standard) / standard.InputPerToken) * inp.Value;
            return fallback;
        }

        var cc = CacheRate("cache_creation_input_token_cost", s => s.CacheWritePerToken, inp.Value);
        var cr = CacheRate("cache_read_input_token_cost", s => s.CacheReadPerToken, inp.Value);
        return new TokenRates(inp.Value, outp.Value, cr, cc);
    }

    private static List<ContextTier> ReadContextTiers(JsonElement entry, TokenRates baseRate)
    {
        var thresholds = new HashSet<int>();
        foreach (var p in entry.EnumerateObject())
        {
            var m = ContextTierInputKeyRegex().Match(p.Name);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var k))
                thresholds.Add(k);
        }
        var tiers = new List<ContextTier>(thresholds.Count);
        foreach (var k in thresholds.OrderByDescending(x => x))
        {
            var suffix = $"_above_{k}k_tokens";
            var rate = ReadTokenRates(entry, suffix, baseRate, baseRate.OutputPerToken) ?? baseRate;
            tiers.Add(new ContextTier(k * 1_000L, rate));
        }
        return tiers;
    }

    private static double? ReadFiniteDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Number) return null;
        var v = el.GetDouble();
        return double.IsFinite(v) ? v : null;
    }

    private static Dictionary<string, ModelRate> CreateBuiltinFallbackRates()
    {
        static ModelRate Make(double inPerM, double outPerM, double crPerM, double cwPerM = 0) =>
            new(new TokenRates(inPerM / 1e6, outPerM / 1e6, crPerM / 1e6, (cwPerM > 0 ? cwPerM : inPerM) / 1e6), []);
        return new Dictionary<string, ModelRate>(StringComparer.OrdinalIgnoreCase)
        {
            ["gemini-4-neon"] = Make(2.5, 15.0, 0.25),
            ["gemini-4-carbon"] = Make(2.0, 12.0, 0.20),
            ["gemini-4-argon"] = Make(1.5, 10.0, 0.15),
            ["gemini-4-hydrogen"] = Make(1.25, 10.0, 0.125),
            ["gemini-3.8-flash"] = Make(0.5, 3.0, 0.05),
            ["gemini-3.5-flash"] = Make(0.3, 2.5, 0.03),
            ["gemini-3.5-flash-lite"] = Make(0.1, 0.4, 0.01),
            ["gemini-3.1-pro"] = Make(2.0, 12.0, 0.20),
            ["gemini-2.5-pro"] = Make(1.25, 10.0, 0.125),
            ["gemini-2.5-flash"] = Make(0.3, 2.5, 0.03),
            ["claude-opus-5-5"] = Make(5.0, 25.0, 0.5, 6.25),
            ["claude-sonnet-5-5"] = Make(3.0, 15.0, 0.3, 3.75),
            ["claude-opus-4-6"] = Make(5.0, 25.0, 0.5, 6.25),
            ["claude-sonnet-4-6"] = Make(3.0, 15.0, 0.3, 3.75),
        };
    }

    private static PricedBreakdown? PriceUsage(
        Dictionary<string, ModelRate> rates,
        string model,
        string rateModel,
        long uncached,
        long cached,
        long cacheCreate,
        long output)
    {
        var rate = LookupRate(rates, rateModel) ?? LookupRate(rates, model);
        if (rate is null) return null;

        var prompt = uncached + cached + cacheCreate;
        var chosen = rate.Base;
        foreach (var tier in rate.ContextTiers)
        {
            if (prompt > tier.ThresholdTokens)
            {
                chosen = tier.Rate;
                break;
            }
        }
        return new PricedBreakdown(
            uncached * chosen.InputPerToken,
            cached * chosen.CacheReadPerToken,
            cacheCreate * chosen.CacheWritePerToken,
            output * chosen.OutputPerToken,
            cached * (chosen.InputPerToken - chosen.CacheReadPerToken));
    }

    private static ModelRate? LookupRate(Dictionary<string, ModelRate> table, string model)
    {
        var key = model.Trim().ToLowerInvariant();
        var bracket = key.IndexOf('[');
        if (bracket >= 0) key = key[..bracket];
        var bare = key.Contains('/') ? key[(key.LastIndexOf('/') + 1)..] : key;
        if (bare.Length == 0 || UnpriceableModels.Contains(bare)) return null;
        return table.TryGetValue(key, out var rate) ? rate : null;
    }

    // ---- SQLite Read-Only + Protobuf Wire Decoder ----

    private DbScanData? ReadDatabaseCached(string canonicalPath, List<string> warnings)
    {
        string fingerprint;
        long fallbackMs;
        try
        {
            var fi = new FileInfo(canonicalPath);
            if (!fi.Exists) return null;
            fallbackMs = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var walPath = canonicalPath + "-wal";
            var walPart = File.Exists(walPath)
                ? $"{new FileInfo(walPath).Length}:{File.GetLastWriteTimeUtc(walPath).Ticks}"
                : "-";
            fingerprint = $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}:{fi.CreationTimeUtc.Ticks}/{walPart}";
        }
        catch
        {
            return null;
        }

        lock (_cacheLock)
        {
            if (_dbCache.TryGetValue(canonicalPath, out var cached) && cached.Fingerprint == fingerprint)
                return cached.Data;
        }

        try
        {
            var data = ReadDatabaseRaw(canonicalPath, Path.GetFileNameWithoutExtension(canonicalPath), fallbackMs);
            lock (_cacheLock) _dbCache[canonicalPath] = new CachedDbEntry(fingerprint, data);
            return data;
        }
        catch (Exception ex)
        {
            warnings.Add($"跳过异常库 {Path.GetFileName(canonicalPath)}：{ex.Message}");
            return null;
        }
    }

    internal static DbScanData? ReadDatabaseRaw(string dbPath, string sessionId, long fallbackTimestampMs)
    {
        var pathBytes = NullTerminatedUtf8(dbPath);
        if (sqlite3_open_v2(pathBytes, out var db, SqliteOpenReadOnly, IntPtr.Zero) != SqliteOk)
        {
            if (db != IntPtr.Zero) sqlite3_close(db);
            return null;
        }

        try
        {
            sqlite3_busy_timeout(db, 150);
            var tables = ReadTableNames(db);
            if (!tables.Contains("gen_metadata") && !tables.Contains("steps"))
                return null;

            var gens = tables.Contains("gen_metadata")
                ? ReadMetadataRows(db, "SELECT rowid, idx, data FROM gen_metadata WHERE rowid > ? ORDER BY rowid LIMIT ?", 1, isStep: false)
                : [];
            long? trajTs = null;
            if (tables.Contains("trajectory_metadata_blob"))
                trajTs = ReadTrajectoryTimestamp(db);
            var steps = tables.Contains("steps")
                ? ReadMetadataRows(db, "SELECT rowid, idx, metadata FROM steps WHERE rowid > ? ORDER BY rowid LIMIT ?", 64, isStep: true)
                : [];

            var models = new Dictionary<int, string?>();
            foreach (var (_, entry) in gens)
                if (entry.ModelId > 0 && IsConcreteModel(entry.Model)) RememberModel(models, entry.ModelId, entry.Model);
            foreach (var (_, entry) in steps)
                if (entry.ModelId > 0 && IsConcreteModel(entry.Model)) RememberModel(models, entry.ModelId, entry.Model);

            var genByIdx = new Dictionary<long, ParsedMeta>();
            foreach (var (idx, entry) in gens) genByIdx[idx] = entry;

            var candidates = new List<UsageCandidate>();
            void Collect(string source, List<(long Idx, ParsedMeta Entry)> list)
            {
                for (var entryIndex = 0; entryIndex < list.Count; entryIndex++)
                {
                    var (idx, entry) = list[entryIndex];
                    for (var uIndex = 0; uIndex < entry.Usages.Count; uIndex++)
                    {
                        var u = entry.Usages[uIndex];
                        var mid = (int)(PbNumberAt(u, 1) > 0 ? PbNumberAt(u, 1) : entry.ModelId);
                        genByIdx.TryGetValue(idx, out var genMeta);
                        bool Matches(ParsedMeta m) => mid == 0 || m.ModelId == mid;
                        var model = Matches(entry) && !string.IsNullOrEmpty(entry.Model)
                            ? entry.Model
                            : (source == "step" && genMeta is not null && Matches(genMeta) ? genMeta.Model : "");

                        var uncached = PbNumberAt(u, 2);
                        var cached = PbNumberAt(u, 5);
                        var cacheCreate = PbNumberAt(u, 4);
                        var rawOut = PbNumberAt(u, 3);
                        var r9 = PbNumberAt(u, 9);
                        var r10 = PbNumberAt(u, 10);
                        var output = Math.Max(rawOut, r9 + r10);
                        var reasoning = Math.Min(output, r9);
                        if (uncached + cached + cacheCreate + output == 0) continue;

                        var keys = new List<string>(3);
                        foreach (var k in new[] { 11, 12, 7 })
                        {
                            var tid = PbTextAt(u, k);
                            if (!string.IsNullOrEmpty(tid)) keys.Add($"antigravity:{k}:{tid}");
                        }
                        if (keys.Count == 0)
                            keys.Add($"antigravity:{sessionId}:{source}:{entryIndex}:{uIndex}");

                        candidates.Add(new UsageCandidate(
                            sessionId,
                            entry.TimestampMs ?? trajTs ?? fallbackTimestampMs,
                            model,
                            mid,
                            IsConcreteModel(model) ? 4 : (!string.IsNullOrEmpty(model) ? 1 : 0),
                            entry.TimestampMs.HasValue ? 2 : (trajTs.HasValue ? 1 : 0),
                            keys,
                            uncached,
                            cached,
                            cacheCreate,
                            output,
                            reasoning));
                    }
                }
            }

            Collect("step", steps);
            Collect("generation", gens);
            return new DbScanData(candidates, models);
        }
        finally
        {
            sqlite3_close(db);
        }
    }

    private static HashSet<string> ReadTableNames(IntPtr db)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sql = NullTerminatedUtf8("SELECT name FROM sqlite_master WHERE type = 'table'");
        if (sqlite3_prepare_v2(db, sql, -1, out var stmt, out _) != SqliteOk) return names;
        try
        {
            while (sqlite3_step(stmt) == SqliteRow)
            {
                var name = ReadUtf8Column(stmt, 0);
                if (!string.IsNullOrEmpty(name)) names.Add(name);
            }
        }
        finally
        {
            sqlite3_finalize(stmt);
        }
        return names;
    }

    private static long? ReadTrajectoryTimestamp(IntPtr db)
    {
        var sql = NullTerminatedUtf8("SELECT data FROM trajectory_metadata_blob");
        if (sqlite3_prepare_v2(db, sql, -1, out var stmt, out _) != SqliteOk) return null;
        try
        {
            while (sqlite3_step(stmt) == SqliteRow)
            {
                var bytes = ReadBlobColumn(stmt, 0);
                if (bytes is null || bytes.Length == 0) continue;
                try
                {
                    var root = ParsePbFields(bytes);
                    var ts = PbTimestampMs(PbNested(root, 2));
                    if (ts.HasValue) return ts;
                }
                catch { }
            }
        }
        finally
        {
            sqlite3_finalize(stmt);
        }
        return null;
    }

    private static List<(long Idx, ParsedMeta Entry)> ReadMetadataRows(IntPtr db, string sqlText, int pageRows, bool isStep)
    {
        var result = new List<(long Idx, ParsedMeta Entry)>();
        var sql = NullTerminatedUtf8(sqlText);
        if (sqlite3_prepare_v2(db, sql, -1, out var stmt, out _) != SqliteOk) return result;
        try
        {
            var afterRowId = long.MinValue;
            while (true)
            {
                sqlite3_reset(stmt);
                sqlite3_clear_bindings(stmt);
                sqlite3_bind_int64(stmt, 1, afterRowId);
                sqlite3_bind_int64(stmt, 2, pageRows);

                var count = 0;
                while (sqlite3_step(stmt) == SqliteRow)
                {
                    count++;
                    afterRowId = sqlite3_column_int64(stmt, 0);
                    if (sqlite3_column_type(stmt, 2) == SqliteNull) continue;
                    var idx = sqlite3_column_int64(stmt, 1);
                    var bytes = ReadBlobColumn(stmt, 2);
                    if (bytes is null || bytes.Length == 0) continue;
                    try
                    {
                        result.Add((idx, ParseMetadata(bytes, isStep)));
                    }
                    catch { }
                }
                if (count < pageRows) break;
            }
        }
        finally
        {
            sqlite3_finalize(stmt);
        }
        result.Sort((a, b) => a.Idx.CompareTo(b.Idx));
        return result;
    }

    private static ParsedMeta ParseMetadata(byte[] raw, bool isStep)
    {
        var root = ParsePbFields(raw);
        if (!isStep && PbBytesAt(root, 1) is null)
            throw new InvalidDataException("Missing generation metadata");
        var data = isStep ? root : PbNested(root, 1);
        var modelMsg = isStep ? PbNested(data, 24) : data;
        var primaryBytes = PbBytesAt(data, isStep ? 9 : 4);
        var primary = primaryBytes is null ? null : ParsePbFields(primaryBytes);
        var usages = new List<Dictionary<int, List<object>>>();
        if (primary is not null) usages.Add(primary);
        if (data.TryGetValue(isStep ? 28 : 17, out var retries))
        {
            foreach (var r in retries)
            {
                if (r is byte[] rb)
                {
                    var retryUsage = PbBytesAt(ParsePbFields(rb), 2);
                    if (retryUsage is not null) usages.Add(ParsePbFields(retryUsage));
                }
            }
        }

        var n1 = NormalizeModelName(PbTextAt(modelMsg, isStep ? 12 : 19));
        var n2 = NormalizeModelName(PbTextAt(modelMsg, isStep ? 8 : 21));
        var model = IsConcreteModel(n1) ? n1
            : IsConcreteModel(n2) ? n2
            : (!string.IsNullOrEmpty(n1) && !GenericModelPrefixRegex().IsMatch(n1)) ? n1
            : (!string.IsNullOrEmpty(n2) && !GenericModelPrefixRegex().IsMatch(n2)) ? n2
            : "";
        var modelId = (int)(PbNumberAt(modelMsg, isStep ? 1 : 3) is > 0 and var m1 ? m1 : (primary is not null ? PbNumberAt(primary, 1) : 0));
        var ts = isStep
            ? (PbTimestampMs(PbNested(data, 8)) ?? PbTimestampMs(PbNested(data, 1)))
            : PbTimestampMs(PbNested(PbNested(data, 9), 4));
        return new ParsedMeta(model, modelId, ts, usages);
    }

    private static string NormalizeModelName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var s = name.ToLowerInvariant();
        s = TrailingParenRegex().Replace(s, "-$1");
        s = WhitespaceRegex().Replace(s, "-");
        if (s.StartsWith("claude-", StringComparison.Ordinal))
        {
            s = ClaudeReorderRegex().Replace(s, "claude-$2-$1").Replace('.', '-');
        }
        return s;
    }

    private static bool IsConcreteModel(string model) =>
        ConcreteModelRegex().IsMatch(model) && !Gemini3FlashAgentRegex().IsMatch(model);

    private static void RememberModel(Dictionary<int, string?> models, int id, string? model)
    {
        if (!models.TryGetValue(id, out var prev))
        {
            models[id] = model;
            return;
        }
        if (prev != model && (prev is null || model is null || AntigravityRateModel(prev) != AntigravityRateModel(model)))
            models[id] = null;
    }

    private static Dictionary<int, List<object>> ParsePbFields(byte[] data)
    {
        var result = new Dictionary<int, List<object>>();
        var offset = 0;
        var len = data.Length;

        ulong ReadVarint()
        {
            ulong val = 0;
            for (var shift = 0; shift < 70; shift += 7)
            {
                if (offset >= len) throw new InvalidDataException("Truncated varint");
                var b = data[offset++];
                val |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80) return val;
            }
            throw new InvalidDataException("Invalid varint");
        }

        while (offset < len)
        {
            var tag = ReadVarint();
            var fieldNum = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (fieldNum <= 0) throw new InvalidDataException("Invalid field number");

            object? val = null;
            if (wire == 0)
            {
                val = (long)ReadVarint();
            }
            else if (wire == 1)
            {
                offset += 8;
                if (offset > len) throw new InvalidDataException("Truncated fixed64");
                continue;
            }
            else if (wire == 5)
            {
                offset += 4;
                if (offset > len) throw new InvalidDataException("Truncated fixed32");
                continue;
            }
            else if (wire == 2)
            {
                var l = (int)ReadVarint();
                if (l < 0 || offset + l > len) throw new InvalidDataException("Truncated bytes");
                var copy = new byte[l];
                Buffer.BlockCopy(data, offset, copy, 0, l);
                offset += l;
                val = copy;
            }
            else
            {
                throw new InvalidDataException($"Unsupported wire type {wire}");
            }

            if (!result.TryGetValue(fieldNum, out var list))
            {
                list = [];
                result[fieldNum] = list;
            }
            list.Add(val);
        }
        return result;
    }

    private static long PbNumberAt(Dictionary<int, List<object>> fields, int key) =>
        fields.TryGetValue(key, out var list) && list.Count > 0 && list[0] is long v ? v : 0;

    private static byte[]? PbBytesAt(Dictionary<int, List<object>> fields, int key) =>
        fields.TryGetValue(key, out var list) && list.Count > 0 && list[0] is byte[] b ? b : null;

    private static Dictionary<int, List<object>> PbNested(Dictionary<int, List<object>> fields, int key)
    {
        var b = PbBytesAt(fields, key);
        return b is null ? [] : ParsePbFields(b);
    }

    private static string PbTextAt(Dictionary<int, List<object>> fields, int key)
    {
        var b = PbBytesAt(fields, key);
        if (b is null || b.Length == 0) return "";
        try { return new UTF8Encoding(false, true).GetString(b).Trim(); }
        catch { return ""; }
    }

    private static long? PbTimestampMs(Dictionary<int, List<object>> fields)
    {
        var sec = PbNumberAt(fields, 1);
        return sec > 0 ? sec * 1000L + (PbNumberAt(fields, 2) / 1_000_000L) : null;
    }

    // ---- winsqlite3.dll P/Invoke ----

    private const int SqliteOpenReadOnly = 0x00000001;
    private const int SqliteOk = 0;
    private const int SqliteRow = 100;
    private const int SqliteNull = 5;

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2(byte[] filenameUtf8, out IntPtr db, int flags, IntPtr vfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close(IntPtr db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sqlUtf8, int nByte, out IntPtr stmt, out IntPtr tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_reset(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_clear_bindings(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_step(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_column_type(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern long sqlite3_column_int64(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_blob(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_column_bytes(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_finalize(IntPtr stmt);

    private static byte[] NullTerminatedUtf8(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        var buf = new byte[utf8.Length + 1];
        Buffer.BlockCopy(utf8, 0, buf, 0, utf8.Length);
        return buf;
    }

    private static string? ReadUtf8Column(IntPtr stmt, int col)
    {
        var ptr = sqlite3_column_text(stmt, col);
        if (ptr == IntPtr.Zero) return null;
        var len = sqlite3_column_bytes(stmt, col);
        if (len <= 0) return string.Empty;
        var buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return Encoding.UTF8.GetString(buf);
    }

    private static byte[]? ReadBlobColumn(IntPtr stmt, int col)
    {
        var len = sqlite3_column_bytes(stmt, col);
        if (len <= 0) return null;
        var ptr = sqlite3_column_blob(stmt, col);
        if (ptr == IntPtr.Zero) return null;
        var buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return buf;
    }

    // ---- Internal Types ----

    public sealed record TokenRates(double InputPerToken, double OutputPerToken, double CacheReadPerToken, double CacheWritePerToken);
    public sealed record ContextTier(long ThresholdTokens, TokenRates Rate);
    public sealed record ModelRate(TokenRates Base, IReadOnlyList<ContextTier> ContextTiers);
    private sealed record PricedBreakdown(double Input, double CacheRead, double CacheWrite, double Output, double CacheSavings);
    private sealed record ParsedMeta(string Model, int ModelId, long? TimestampMs, List<Dictionary<int, List<object>>> Usages);

    internal sealed record UsageCostEvent(long TimestampMs, bool IsThirdParty, double CostUsd);
    internal sealed record UsageCandidate(
        string SessionId, long TimestampMs, string Model, int ModelId, int ModelQuality, int TsQuality,
        List<string> Keys, long UncachedInput, long CachedInput, long CacheCreation, long Output, long Reasoning);

    internal sealed record DbScanData(List<UsageCandidate> Candidates, Dictionary<int, string?> Models);
    private sealed record CachedDbEntry(string Fingerprint, DbScanData? Data);

    private sealed class DedupGroup
    {
        public int Parent;
        public int Size;
        public int Owner;
        public string AccountKey = "";
        public string DisplayName = "";
        public string SessionId = "";
        public long TimestampMs;
        public string Model = "";
        public int ModelQuality;
        public int TsQuality;
        public long UncachedInput;
        public long CachedInput;
        public long CacheCreation;
        public long Output;
        public long Reasoning;
    }

    private sealed class MutableDay
    {
        public double CostUsd;
        public long Tokens;
        public HashSet<string> Sessions { get; } = new(StringComparer.Ordinal);
    }

    private sealed class MutableAccount(string key, string display)
    {
        public string AccountKey { get; } = key;
        public string DisplayName { get; } = display;
        public HashSet<string> Sessions { get; } = new(StringComparer.Ordinal);
        public long Uncached, Cached, CacheCreate, Output, Reasoning;
        public double CostUsd, CacheSavingsUsd;
        public Dictionary<string, long> ModelTokens { get; } = new(StringComparer.OrdinalIgnoreCase);
        public long TotalTokens => Uncached + Cached + CacheCreate + Output;
    }

    private sealed class MutableModel(string model, string rateModel)
    {
        public string Model { get; } = model;
        public string RateModel { get; } = rateModel;
        public HashSet<string> Sessions { get; } = new(StringComparer.Ordinal);
        public long Uncached, Cached, CacheCreate, Output, Reasoning;
        public double CostUsd, CacheSavingsUsd;
        public bool IsUnpriced;
        public long TotalTokens => Uncached + Cached + CacheCreate + Output;
    }
}
