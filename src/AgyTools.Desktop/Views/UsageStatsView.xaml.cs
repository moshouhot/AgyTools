using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using AgyTools.Core.Services;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using WpfEllipse = System.Windows.Shapes.Ellipse;
using WpfLine = System.Windows.Shapes.Line;
using WpfPath = System.Windows.Shapes.Path;
using WpfPoint = System.Windows.Point;
using WpfRadioButton = System.Windows.Controls.RadioButton;

namespace AgyTools.Desktop.Views;

public sealed class AccountUsageRowVm
{
    public string DisplayName { get; init; } = "";
    public string SessionsText { get; init; } = "";
    public string TokensText { get; init; } = "";
    public string CostText { get; init; } = "";
    public string SubDetailText { get; init; } = "";
    public double SharePercent { get; init; }
    public MediaBrush DotBrush { get; init; } = UiFormatting.BrushHealthy;
}

public sealed class ModelUsageRowVm
{
    public string ModelName { get; init; } = "";
    public string ModelTooltip { get; init; } = "";
    public string SubText { get; init; } = "";
    public string TokensText { get; init; } = "";
    public string CostText { get; init; } = "";
    public double SharePercent { get; init; }
}

public partial class UsageStatsView : System.Windows.Controls.UserControl
{
    private static readonly MediaBrush[] AccountPalette =
    [
        Freeze(MediaColor.FromRgb(0x7C, 0x3A, 0xED)), // purple
        Freeze(MediaColor.FromRgb(0x25, 0x63, 0xEB)), // blue
        Freeze(MediaColor.FromRgb(0x0D, 0x94, 0x88)), // teal
        Freeze(MediaColor.FromRgb(0xD9, 0x77, 0x06)), // amber
        Freeze(MediaColor.FromRgb(0xDB, 0x27, 0x77)), // pink
        Freeze(MediaColor.FromRgb(0x4F, 0x46, 0xE5)), // indigo
    ];

    private static readonly MediaBrush ChartStrokeBrush = Freeze(MediaColor.FromRgb(0x7C, 0x3A, 0xED));
    private static readonly MediaBrush ChartGridBrush = Freeze(MediaColor.FromRgb(0xEA, 0xEC, 0xF0));
    private static readonly MediaBrush ChartAxisBrush = Freeze(MediaColor.FromRgb(0x98, 0xA2, 0xB3));

    private UsageStatsService? _service;
    private string? _filterEmail;
    private UsageTimeRange _selectedRange = UsageTimeRange.Last7Days;
    private UsageStatsReport? _currentReport;
    private CancellationTokenSource? _loadCts;

    public UsageStatsView()
    {
        InitializeComponent();
        Unloaded += (_, _) => CancelPendingLoad();
    }

    private static SolidColorBrush Freeze(MediaColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public void BindService(UsageStatsService service, string? filterEmail = null, UsageTimeRange initialRange = UsageTimeRange.Last7Days)
    {
        _service = service;
        _filterEmail = string.IsNullOrWhiteSpace(filterEmail) ? null : filterEmail.Trim();
        _selectedRange = initialRange;
        SyncRangeRadios(initialRange);
        _ = LoadAsync(forceRefreshRates: false);
    }

    /// <summary>Renders a precomputed report directly (used by offline smoke tests).</summary>
    public void RenderSyntheticReport(UsageStatsReport report)
    {
        _service = null;
        _filterEmail = report.FilterEmail;
        _selectedRange = report.Range;
        SyncRangeRadios(report.Range);
        RefreshStatsButton.IsEnabled = false;
        ApplyReport(report);
    }

    private void SyncRangeRadios(UsageTimeRange range)
    {
        RangeTodayRadio.IsChecked = range == UsageTimeRange.Today;
        Range7Radio.IsChecked = range == UsageTimeRange.Last7Days;
        Range30Radio.IsChecked = range == UsageTimeRange.Last30Days;
        RangeAllRadio.IsChecked = range == UsageTimeRange.AllTime;
    }

    private void CancelPendingLoad()
    {
        try { _loadCts?.Cancel(); } catch { }
        try { _loadCts?.Dispose(); } catch { }
        _loadCts = null;
    }

    private async Task LoadAsync(bool forceRefreshRates)
    {
        if (_service is null) return;
        CancelPendingLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        RefreshStatsButton.IsEnabled = false;
        RefreshStatsButton.Content = "统计中…";
        if (_currentReport is null)
        {
            DashboardContent.Visibility = Visibility.Collapsed;
            StatusBanner.Visibility = Visibility.Visible;
            StatusBannerTitle.Text = "正在扫描 T3 Code 本地对话用量…";
            StatusBannerSub.Text = "只读解析本地对话数据库并按 LiteLLM 公开价目表估算费用，不会向 Google 发起任何接口请求。";
        }

        try
        {
            var report = await _service.ComputeReportAsync(_selectedRange, _filterEmail, forceRefreshRates, cts.Token);
            if (!cts.IsCancellationRequested)
                ApplyReport(report);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                DashboardContent.Visibility = Visibility.Collapsed;
                StatusBanner.Visibility = Visibility.Visible;
                StatusBannerTitle.Text = "未能完成用量统计";
                StatusBannerSub.Text = SafeLogger.Redact(ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                RefreshStatsButton.IsEnabled = true;
                RefreshStatsButton.Content = "刷新统计";
            }
        }
    }

    private void ApplyReport(UsageStatsReport report)
    {
        _currentReport = report;
        var isSingleAccount = !string.IsNullOrEmpty(report.FilterEmail);

        MetaInfoText.Text = $"{report.PricingSource} · 已扫描 {report.ScannedInstances} 个 T3 实例 / {report.ScannedDatabases} 个对话库";

        if (report.Records == 0)
        {
            DashboardContent.Visibility = Visibility.Collapsed;
            StatusBanner.Visibility = Visibility.Visible;
            StatusBannerTitle.Text = isSingleAccount
                ? $"该账号在所选时间段内暂无 T3 Code 对话用量"
                : "所选时间段内暂无 T3 Code 对话用量";
            StatusBannerSub.Text = isSingleAccount
                ? $"统计范围：{report.SinceDay} ~ {report.UntilDay}（已忽略共享 .gemini/antigravity-cli 目录）。可切换「近 30 天」或「全部」查看历史记录。"
                : $"统计范围：{report.SinceDay} ~ {report.UntilDay}（仅统计 T3 Code 隔离实例目录，已忽略 .gemini/antigravity-cli）。";
            return;
        }

        StatusBanner.Visibility = Visibility.Collapsed;
        DashboardContent.Visibility = Visibility.Visible;

        TotalCostText.Text = FormatUsd(report.TotalCostUsd);
        SessionSubtitleText.Text = $"{report.Sessions} 个会话 · API 估算";
        ScopeBadgeText.Text = isSingleAccount ? report.FilterEmail! : $"Antigravity · {report.ByAccount.Count} 个账号";
        TokenHeadlineText.Text = $"{FormatTokens(report.Totals.TotalTokens)} token · 缓存命中 {report.Totals.CacheHitRate * 100.0:0.0}%";
        DateRangeText.Text = $"{report.SinceDay} ~ {report.UntilDay}";

        KpiTotalTokensText.Text = FormatTokens(report.Totals.TotalTokens);
        KpiCachedInputText.Text = FormatTokens(report.Totals.CachedInputTokens);
        KpiUncachedInputText.Text = FormatTokens(report.Totals.UncachedInputTokens);
        KpiOutputText.Text = FormatTokens(report.Totals.OutputTokens);
        KpiCacheSavingsText.Text = FormatUsd(report.CacheSavingsUsd);

        // Cost breakdown stacked bar
        var sumCat = report.InputCostUsd + report.CacheReadCostUsd + report.CacheWriteCostUsd + report.OutputCostUsd;
        if (sumCat > 0)
        {
            CatInputCol.Width = new GridLength(Math.Max(0, report.InputCostUsd), GridUnitType.Star);
            CatCacheReadCol.Width = new GridLength(Math.Max(0, report.CacheReadCostUsd), GridUnitType.Star);
            CatCacheWriteCol.Width = new GridLength(Math.Max(0, report.CacheWriteCostUsd), GridUnitType.Star);
            CatOutputCol.Width = new GridLength(Math.Max(0, report.OutputCostUsd), GridUnitType.Star);
        }
        else
        {
            CatInputCol.Width = new GridLength(1, GridUnitType.Star);
            CatCacheReadCol.Width = new GridLength(0, GridUnitType.Star);
            CatCacheWriteCol.Width = new GridLength(0, GridUnitType.Star);
            CatOutputCol.Width = new GridLength(0, GridUnitType.Star);
        }
        CatInputLegend.Text = $"输入 {FormatUsd(report.InputCostUsd)}";
        CatCacheReadLegend.Text = $"缓存读取 {FormatUsd(report.CacheReadCostUsd)}";
        CatCacheWritePanel.Visibility = report.CacheWriteCostUsd > 0.005 ? Visibility.Visible : Visibility.Collapsed;
        CatCacheWriteLegend.Text = $"缓存写入 {FormatUsd(report.CacheWriteCostUsd)}";
        CatOutputLegend.Text = $"输出 {FormatUsd(report.OutputCostUsd)}";

        // Per-account breakdown (all-accounts mode only)
        if (!isSingleAccount && report.ByAccount.Count > 0)
        {
            AccountsSection.Visibility = Visibility.Visible;
            AccountsCountHint.Text = $"共 {report.ByAccount.Count} 个账号 · 已合并同邮箱多实例";
            AccountsBreakdownList.ItemsSource = report.ByAccount.Select((a, idx) => new AccountUsageRowVm
            {
                DisplayName = a.DisplayName,
                SessionsText = $"{a.Sessions} 个会话 · 占比 {a.SharePercent:0.0}%",
                TokensText = $"{FormatTokens(a.Totals.TotalTokens)} token",
                CostText = FormatUsd(a.CostUsd),
                SubDetailText = $"缓存节省 {FormatUsd(a.CacheSavingsUsd)}" + (string.IsNullOrEmpty(a.PrimaryModel) ? "" : $" · 主力 {a.PrimaryModel}"),
                SharePercent = Math.Clamp(a.SharePercent, 0, 100),
                DotBrush = AccountPalette[idx % AccountPalette.Length],
            }).ToList();
        }
        else
        {
            AccountsSection.Visibility = Visibility.Collapsed;
            AccountsBreakdownList.ItemsSource = Array.Empty<AccountUsageRowVm>();
        }

        // Per-model breakdown
        ModelsNoteText.Text = report.UnpricedRecords > 0
            ? $"共 {report.ByModel.Count} 个模型（含 {report.UnpricedRecords} 条未定价记录）"
            : $"共 {report.ByModel.Count} 个模型 · 100% 命中价目表";
        ModelsBreakdownList.ItemsSource = report.ByModel.Select(m => new ModelUsageRowVm
        {
            ModelName = m.Model,
            ModelTooltip = m.Model == m.RateModel ? m.Model : $"{m.Model}（按 {m.RateModel} 计价）",
            SubText = $"{m.Sessions} 会话 · 输出 {FormatTokens(m.Totals.OutputTokens)} · 占比 {m.SharePercent:0.0}%",
            TokensText = $"{FormatTokens(m.Totals.TotalTokens)}",
            CostText = m.IsUnpriced && m.CostUsd <= 0 ? "未定价" : FormatUsd(m.CostUsd),
            SharePercent = Math.Clamp(m.SharePercent, 0, 100),
        }).ToList();

        DrawDailyChart();
    }

    private void ChartCanvas_OnSizeChanged(object sender, SizeChangedEventArgs e) => DrawDailyChart();

    private void DrawDailyChart()
    {
        ChartCanvas.Children.Clear();
        var series = _currentReport?.DailySeries;
        if (series is null || series.Count == 0) return;

        var width = ChartCanvas.ActualWidth;
        var height = ChartCanvas.ActualHeight;
        if (width < 80 || height < 60) return;

        const double padLeft = 58;
        const double padRight = 14;
        const double padTop = 10;
        const double padBottom = 22;
        var plotW = Math.Max(10, width - padLeft - padRight);
        var plotH = Math.Max(10, height - padTop - padBottom);

        var maxVal = series.Max(p => p.CostUsd);
        var niceMax = ComputeNiceAxisMax(maxVal);

        // Horizontal gridlines & Y-axis labels (0%, 50%, 100%)
        for (var step = 0; step <= 2; step++)
        {
            var frac = step / 2.0;
            var y = padTop + plotH * (1.0 - frac);
            var gridLine = new WpfLine
            {
                X1 = padLeft,
                X2 = padLeft + plotW,
                Y1 = y,
                Y2 = y,
                Stroke = ChartGridBrush,
                StrokeThickness = 1,
            };
            ChartCanvas.Children.Add(gridLine);

            var labelVal = niceMax * frac;
            var yLbl = new TextBlock
            {
                Text = step == 0 ? "0" : FormatUsdCompact(labelVal),
                FontSize = 10,
                Foreground = ChartAxisBrush,
                Width = padLeft - 8,
                TextAlignment = TextAlignment.Right,
            };
            Canvas.SetLeft(yLbl, 0);
            Canvas.SetTop(yLbl, y - 7);
            ChartCanvas.Children.Add(yLbl);
        }

        // Compute plotted coordinates
        var pts = new List<WpfPoint>(series.Count);
        for (var i = 0; i < series.Count; i++)
        {
            var x = series.Count == 1
                ? padLeft + plotW / 2.0
                : padLeft + plotW * ((double)i / (series.Count - 1));
            var y = padTop + plotH * (1.0 - Math.Clamp(series[i].CostUsd / niceMax, 0.0, 1.0));
            pts.Add(new WpfPoint(x, y));
        }

        var baselineY = padTop + plotH;

        if (pts.Count == 1)
        {
            // Single-day bar
            var barW = Math.Min(42, plotW * 0.25);
            var bar = new System.Windows.Shapes.Rectangle
            {
                Width = barW,
                Height = Math.Max(2, baselineY - pts[0].Y),
                RadiusX = 4,
                RadiusY = 4,
                Fill = new SolidColorBrush(MediaColor.FromArgb(0xCC, 0x7C, 0x3A, 0xED)),
                ToolTip = $"{series[0].IsoDay}\n费用：{FormatUsd(series[0].CostUsd)}\nToken：{FormatTokens(series[0].TotalTokens)} · {series[0].Sessions} 会话",
            };
            Canvas.SetLeft(bar, pts[0].X - barW / 2.0);
            Canvas.SetTop(bar, pts[0].Y);
            ChartCanvas.Children.Add(bar);
        }
        else
        {
            // Smooth Catmull-Rom -> Cubic Bezier spline clamped within [padTop, baselineY]
            var strokeGeo = BuildSmoothCurveGeometry(pts, padTop, baselineY, closeToBaseline: false);
            var fillGeo = BuildSmoothCurveGeometry(pts, padTop, baselineY, closeToBaseline: true);

            var fillPath = new WpfPath
            {
                Data = fillGeo,
                Fill = new LinearGradientBrush(
                    MediaColor.FromArgb(0x3D, 0x7C, 0x3A, 0xED),
                    MediaColor.FromArgb(0x05, 0x7C, 0x3A, 0xED),
                    90),
            };
            ChartCanvas.Children.Add(fillPath);

            var strokePath = new WpfPath
            {
                Data = strokeGeo,
                Stroke = ChartStrokeBrush,
                StrokeThickness = 2.0,
                StrokeLineJoin = PenLineJoin.Round,
            };
            ChartCanvas.Children.Add(strokePath);

            // Hover markers
            var dotRadius = series.Count <= 14 ? 3.2 : 2.2;
            for (var i = 0; i < pts.Count; i++)
            {
                var p = series[i];
                var dot = new WpfEllipse
                {
                    Width = dotRadius * 2,
                    Height = dotRadius * 2,
                    Fill = System.Windows.Media.Brushes.White,
                    Stroke = ChartStrokeBrush,
                    StrokeThickness = 1.6,
                    ToolTip = $"{p.IsoDay}\n费用：{FormatUsd(p.CostUsd)}\nToken：{FormatTokens(p.TotalTokens)} · {p.Sessions} 会话",
                };
                Canvas.SetLeft(dot, pts[i].X - dotRadius);
                Canvas.SetTop(dot, pts[i].Y - dotRadius);
                ChartCanvas.Children.Add(dot);
            }
        }

        // X-axis date ticks (first, middle, last)
        var labelIndices = series.Count switch
        {
            1 => new[] { 0 },
            2 => new[] { 0, 1 },
            _ => new[] { 0, series.Count / 2, series.Count - 1 },
        };
        foreach (var idx in labelIndices.Distinct())
        {
            var lbl = new TextBlock
            {
                Text = series[idx].ShortLabel,
                FontSize = 10,
                Foreground = ChartAxisBrush,
            };
            lbl.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            var xPos = pts[idx].X - lbl.DesiredSize.Width / 2.0;
            xPos = Math.Clamp(xPos, padLeft, padLeft + plotW - lbl.DesiredSize.Width);
            Canvas.SetLeft(lbl, xPos);
            Canvas.SetTop(lbl, baselineY + 5);
            ChartCanvas.Children.Add(lbl);
        }
    }

    private static PathGeometry BuildSmoothCurveGeometry(List<WpfPoint> pts, double minY, double maxY, bool closeToBaseline)
    {
        var fig = new PathFigure
        {
            StartPoint = closeToBaseline ? new WpfPoint(pts[0].X, maxY) : pts[0],
            IsClosed = closeToBaseline,
            IsFilled = closeToBaseline,
        };
        if (closeToBaseline)
            fig.Segments.Add(new LineSegment(pts[0], isStroked: false));

        for (var i = 0; i < pts.Count - 1; i++)
        {
            var p0 = pts[Math.Max(0, i - 1)];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = pts[Math.Min(pts.Count - 1, i + 2)];

            var cp1 = new WpfPoint(
                p1.X + (p2.X - p0.X) / 6.0,
                Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6.0, minY, maxY));
            var cp2 = new WpfPoint(
                p2.X - (p3.X - p1.X) / 6.0,
                Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6.0, minY, maxY));
            fig.Segments.Add(new BezierSegment(cp1, cp2, p2, isStroked: !closeToBaseline));
        }

        if (closeToBaseline)
            fig.Segments.Add(new LineSegment(new WpfPoint(pts[^1].X, maxY), isStroked: false));

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }

    private static double ComputeNiceAxisMax(double maxVal)
    {
        if (maxVal <= 0) return 10.0;
        var exp = Math.Pow(10, Math.Floor(Math.Log10(maxVal)));
        var frac = maxVal / exp;
        var nice = frac <= 1.2 ? 1.5
            : frac <= 2.0 ? 2.0
            : frac <= 3.0 ? 3.0
            : frac <= 5.0 ? 5.0
            : 10.0;
        return nice * exp;
    }

    private void RangeRadio_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfRadioButton { Tag: string tag }) return;
        if (!Enum.TryParse<UsageTimeRange>(tag, out var parsed) || parsed == _selectedRange) return;
        _selectedRange = parsed;
        _ = LoadAsync(forceRefreshRates: false);
    }

    private void RefreshStats_OnClick(object sender, RoutedEventArgs e) =>
        _ = LoadAsync(forceRefreshRates: true);

    public static string FormatUsd(double amount) =>
        $"US${amount.ToString("N2", CultureInfo.InvariantCulture)}";

    private static string FormatUsdCompact(double amount) =>
        amount >= 100
            ? $"US${amount.ToString("0", CultureInfo.InvariantCulture)}"
            : $"US${amount.ToString("0.00", CultureInfo.InvariantCulture)}";

    public static string FormatTokens(long count)
    {
        if (count >= 1_000_000_000) return $"{count / 1_000_000_000.0:0.00}B";
        if (count >= 1_000_000)
        {
            var m = count / 1_000_000.0;
            return m >= 100 ? $"{m:0}M" : $"{m:0.0}M";
        }
        if (count >= 1_000) return $"{count / 1_000.0:0.0}K";
        return count.ToString(CultureInfo.InvariantCulture);
    }
}
