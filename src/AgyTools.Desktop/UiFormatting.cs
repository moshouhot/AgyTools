using System.Windows;
using System.Windows.Media;
using AgyTools.Core.Models;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;

namespace AgyTools.Desktop;

public static class UiFormatting
{
    private static readonly Dictionary<string, string> BucketNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gemini-five-hour"] = "Gemini · 5 小时",
        ["gemini-5h"] = "Gemini · 5 小时",
        ["gemini-weekly"] = "Gemini · 每周",
        ["3p-5h"] = "Claude / GPT · 5 小时",
        ["3p-weekly"] = "Claude / GPT · 每周",
        ["gemini-argon-wtu-weekly"] = "Gemini 4 Argon · 每周",
    };

    private static readonly Dictionary<string, string> Errors = new(StringComparer.Ordinal)
    {
        ["usage_verification_required"] = "需验证账号：请先通过 AGY 正常登录一次，完成官方提示后重试额度。",
        ["usage_ineligible"] = "账号使用资格检查未通过：请先通过 AGY 正常登录一次，按官方提示处理。",
        ["profile_changed"] = "登录档案已被其他操作更新，本次结果未覆盖；请重试。",
        ["profile_io"] = "登录档案暂时无法读写，已有登录和额度仍保留。",
        ["state_unavailable"] = "本地数据暂时无法写入，请稍后重试。",
        ["usage_not_isolated"] = "未确认独立文件模式，已丢弃结果；没有切换账号补查。",
        ["usage_wrong_account"] = "查询返回了其他账号，已丢弃结果。",
        ["usage_profile_save"] = "AGY 未能保存续期后的登录文件，请重试或重新登录。",
        ["profile_exists"] = "该账号已有不同的登录档案，已保留原档案。",
        ["backup_format"] = "不是有效的 AGY 原始登录 JSON 文件。",
        ["profile_missing"] = "尚未保存登录档案；请先保存当前登录、导入档案或独立登录。",
        ["switch_empty_restored"] = "目标账号核对失败，已撤回写入并恢复未登录状态。",
        ["switch_source"] = "当前系统登录状态已变化，未覆盖；请先刷新核对。",
        ["backup_wrong_account"] = "新 CLI 返回了不同的账号，未切换。",
        ["switch_reverted"] = "目标账号核对失败，已自动切回并确认原账号。",
        ["switch_unverified"] = "未能核对目标，已停止写入并锁定后续切换；请在顶部黄色条中处理。",
        ["switch_recovery_pending"] = "存在未完成的切换恢复事务，请先在顶部黄色提示条中处理。",
        ["profile_busy"] = "另一项登录操作正在进行，请稍后重试。",
        ["usage_network"] = "未能连接 AGY 额度服务，历史额度仍保留。",
        ["usage_rate_limited"] = "触发请求限流，已暂停本轮刷新，稍后自动重试。",
        ["usage_format"] = "AGY 返回了无法识别的额度格式，历史额度仍保留。",
        ["usage_failed"] = "已确认登录，但 AGY 未返回额度。",
        ["agy_not_found"] = "未找到 agy.exe，请在「版本更新」中选择路径。",
        ["agy_sign_in_required"] = "当前 AGY 尚未登录。",
        ["usage_unverified_version"] = "此 AGY 版本尚未完成兼容性检查，可点击「兼容性检查」验证。",
        ["usage_identity_unconfirmed"] = "未能核对当前默认账号，原记录已保留。",
        ["usage_timeout"] = "后台查询超时，原额度已保留。",
        ["invalid_bundle"] = "不是有效的 AGY 账号备份压缩包，未写入任何数据。",
        ["export_exists"] = "文件已存在，请选择新文件名。",
        ["export_empty"] = "当前没有可导出的账号。",
        ["update_busy"] = "另一项 AGY 更新正在进行，请稍候。",
        ["antigravity_path_unavailable"] = "未找到可重启的 Antigravity Desktop 可执行文件路径，请手动重启。",
        ["antigravity_restart_failed"] = "已结束 Antigravity Desktop，但重新启动失败，请手动启动。",
    };

    public static readonly MediaBrush BrushHealthy = Freeze(MediaColor.FromRgb(0x25, 0x63, 0xEB));
    public static readonly MediaBrush BrushWarn = Freeze(MediaColor.FromRgb(0xD9, 0x77, 0x06));
    public static readonly MediaBrush BrushLow = Freeze(MediaColor.FromRgb(0xDC, 0x26, 0x26));
    public static readonly MediaBrush BrushMuted = Freeze(MediaColor.FromRgb(0x66, 0x70, 0x85));
    public static readonly MediaBrush BrushInk = Freeze(MediaColor.FromRgb(0x17, 0x20, 0x33));

    private static readonly MediaBrush TierUltraBg = Freeze(MediaColor.FromRgb(0xF3, 0xE8, 0xFF));
    private static readonly MediaBrush TierUltraFg = Freeze(MediaColor.FromRgb(0x7E, 0x22, 0xCE));
    private static readonly MediaBrush TierProBg = Freeze(MediaColor.FromRgb(0xEE, 0xF2, 0xFF));
    private static readonly MediaBrush TierProFg = Freeze(MediaColor.FromRgb(0x43, 0x38, 0xCA));
    private static readonly MediaBrush TierPlusBg = Freeze(MediaColor.FromRgb(0xEC, 0xFE, 0xFF));
    private static readonly MediaBrush TierPlusFg = Freeze(MediaColor.FromRgb(0x0E, 0x74, 0x90));
    private static readonly MediaBrush TierEnterpriseBg = Freeze(MediaColor.FromRgb(0xFE, 0xF3, 0xC7));
    private static readonly MediaBrush TierEnterpriseFg = Freeze(MediaColor.FromRgb(0xB4, 0x53, 0x09));
    private static readonly MediaBrush TierFreeBg = Freeze(MediaColor.FromRgb(0xF2, 0xF4, 0xF7));
    private static readonly MediaBrush TierFreeFg = Freeze(MediaColor.FromRgb(0x47, 0x54, 0x67));

    public static (string Label, MediaBrush Bg, MediaBrush Fg)? FormatPlanTierBadge(string? rawTier)
    {
        if (string.IsNullOrWhiteSpace(rawTier)) return null;
        var t = rawTier.Trim();
        var lower = t.ToLowerInvariant();
        if (lower.Contains("ultra")) return ("Ultra", TierUltraBg, TierUltraFg);
        if (lower.Contains("pro")) return ("Pro", TierProBg, TierProFg);
        if (lower.Contains("plus")) return ("Plus", TierPlusBg, TierPlusFg);
        if (lower.Contains("enterprise") || lower.Contains("business") || lower.Contains("workspace"))
            return ("Enterprise", TierEnterpriseBg, TierEnterpriseFg);
        if (lower.Contains("free") || lower.Contains("standard") || lower.Contains("legacy"))
            return ("Free", TierFreeBg, TierFreeFg);
        var label = t.Length > 16 ? t[..16] : t;
        return (label, TierFreeBg, TierFreeFg);
    }

    private static SolidColorBrush Freeze(MediaColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static string BucketLabel(string key) =>
        BucketNames.TryGetValue(key, out var name) ? name : key;

    public static string ErrorText(string? code, string fallback = "操作未完成。") =>
        !string.IsNullOrEmpty(code) && Errors.TryGetValue(code, out var msg) ? msg : fallback;

    public static (string Text, double? Fraction, MediaBrush Brush) FormatBucket(QuotaBucket b)
    {
        if (b.Disabled) return ("不可用", null, BrushMuted);
        if (b.RemainingFraction.HasValue)
        {
            var f = b.RemainingFraction.Value;
            var pct = f * 100.0;
            var text = pct.ToString("0.##") + "%";
            var brush = f <= 0.10 ? BrushLow : f <= 0.30 ? BrushWarn : BrushHealthy;
            return (text, f, brush);
        }
        if (b.RemainingAmount.HasValue)
            return (b.RemainingAmount.Value.ToString("0.##"), null, BrushInk);
        return ("未知", null, BrushMuted);
    }

    public static string LocalTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso) || !DateTimeOffset.TryParse(iso, out var dt))
            return "未知";
        return dt.ToLocalTime().ToString("MM-dd HH:mm");
    }

    public static string FormatMinuteSecond(TimeSpan value)
    {
        var totalSeconds = Math.Max(0L, (long)Math.Floor(value.TotalSeconds));
        if (totalSeconds >= 3600)
        {
            var hours = totalSeconds / 3600;
            var mins = (totalSeconds % 3600) / 60;
            return $"{hours}小时{mins:00}分";
        }
        return $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
    }

    public static string FormatRefreshStatus(
        string? capturedAtIso,
        TimeSpan cacheLifetime,
        bool autoRefreshEnabled,
        bool canAutoRefresh,
        bool isRefreshing,
        bool waitingGap,
        DateTimeOffset? nextDueUtc = null)
    {
        if (isRefreshing) return waitingGap ? "等待刷新队列…" : "正在刷新额度…";
        if (string.IsNullOrWhiteSpace(capturedAtIso) || !DateTimeOffset.TryParse(capturedAtIso, out var captured))
            return "尚未更新";

        var now = DateTimeOffset.UtcNow;
        var age = now - captured;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        var ageText = FormatMinuteSecond(age);

        if (!autoRefreshEnabled)
            return $"额度更新于 {ageText} 前 · 自动刷新已关闭";
        if (!canAutoRefresh)
            return $"额度更新于 {ageText} 前";

        var due = nextDueUtc ?? (captured + cacheLifetime);
        var untilNext = due - now;
        if (untilNext <= TimeSpan.Zero)
            return $"额度更新于 {ageText} 前 · 即将更新";
        return $"额度更新于 {ageText} 前 · 距下次更新 {FormatMinuteSecond(untilNext)}";
    }

    public static string RelativeTime(string? iso, bool isReset = false)
    {
        if (string.IsNullOrWhiteSpace(iso) || !DateTimeOffset.TryParse(iso, out var dt))
            return isReset ? "重置未知" : "更新时间未知";
        var delta = (dt - DateTimeOffset.UtcNow).TotalSeconds;
        if (isReset && delta <= 0) return "已到重置时间";
        var sec = isReset ? delta : -delta;
        if (sec < 60) return isReset ? "即将重置" : "刚刚更新";
        var (unit, div) = sec >= 86400 ? ("天", 86400.0) : sec >= 3600 ? ("小时", 3600.0) : ("分钟", 60.0);
        var n = isReset ? (int)Math.Ceiling(sec / div) : (int)Math.Floor(sec / div);
        return isReset ? $"约 {n} {unit}后重置" : $"{n} {unit}前更新";
    }

    public static string FormatShortUsd(double usd)
    {
        var v = Math.Max(0, usd);
        return v >= 1000.0
            ? $"${v.ToString("0", System.Globalization.CultureInfo.InvariantCulture)}"
            : $"${v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}";
    }

    public static string FormatQuotaValueCompact(AccountQuotaValueEstimate? est) =>
        est is null ? "" : $"{FormatShortUsd(est.Available5hUsd)}/5h {FormatShortUsd(est.AvailableWeeklyUsd)}/1w";

    public static string FormatQuotaValueTooltip(AccountQuotaValueEstimate? est)
    {
        if (est is null) return "";
        var sourceLabel = est.Source switch
        {
            "self" => "本账号实测校准（按本机 T3 消耗与额度扣减自动推算）",
            "tier_peer" => "同套餐账号实测中位数（待本账号产生消耗后自动细化）",
            _ => "套餐参考基准（刷新并产生消耗后将自动校准）",
        };
        var lines = new List<string>
        {
            $"预估剩余可用价值：5h 约 {FormatShortUsd(est.Available5hUsd)} · 1周 约 {FormatShortUsd(est.AvailableWeeklyUsd)}",
            $"满额折算预估：5h 约 {FormatShortUsd(est.Full5hUsd)} · 1周 约 {FormatShortUsd(est.FullWeeklyUsd)}",
        };
        var poolParts = new List<string>();
        if (est.GeminiAvailable5hUsd > 0 || est.GeminiAvailableWeeklyUsd > 0)
            poolParts.Add($"Gemini {FormatShortUsd(est.GeminiAvailable5hUsd)}/5h · {FormatShortUsd(est.GeminiAvailableWeeklyUsd)}/1w");
        if (est.ThirdPartyAvailable5hUsd > 0 || est.ThirdPartyAvailableWeeklyUsd > 0)
            poolParts.Add($"Claude/GPT {FormatShortUsd(est.ThirdPartyAvailable5hUsd)}/5h · {FormatShortUsd(est.ThirdPartyAvailableWeeklyUsd)}/1w");
        if (poolParts.Count > 0)
            lines.Add("分池剩余：" + string.Join(" | ", poolParts));
        lines.Add($"测算依据：{sourceLabel}");
        return string.Join("\n", lines);
    }

    private static readonly MediaBrush BrushValueCalibrated = Freeze(MediaColor.FromRgb(0x47, 0x54, 0x67));
    private static readonly MediaBrush BrushValueEstimated = Freeze(MediaColor.FromRgb(0x98, 0xA2, 0xB3));
    private static readonly MediaBrush BrushValueDepleted = Freeze(MediaColor.FromRgb(0xB4, 0x53, 0x09));

    public static MediaBrush QuotaValueBrush(AccountQuotaValueEstimate? est)
    {
        if (est is null) return BrushValueEstimated;
        if (est.AvailableWeeklyUsd <= 0.05 && est.Available5hUsd <= 0.05)
            return BrushValueDepleted;
        return string.Equals(est.Source, "self", StringComparison.OrdinalIgnoreCase)
            ? BrushValueCalibrated
            : BrushValueEstimated;
    }

    public static FontWeight QuotaValueFontWeight(AccountQuotaValueEstimate? est) =>
        est is not null && (string.Equals(est.Source, "self", StringComparison.OrdinalIgnoreCase) ||
            (est.AvailableWeeklyUsd <= 0.05 && est.Available5hUsd <= 0.05))
            ? FontWeights.SemiBold
            : FontWeights.Normal;
}
