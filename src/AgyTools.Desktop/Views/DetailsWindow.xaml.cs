using System.Windows;
using AgyTools.Core.Models;
using AgyTools.Core.Services;

namespace AgyTools.Desktop.Views;

public partial class DetailsWindow : Window
{
    public sealed record BucketRow(string Name, string Remaining, string ResetTime);

    public DetailsWindow(AccountEntry account, UsageStatsService usageStats)
    {
        InitializeComponent();
        PopulateHeaderAndQuota(account);
        AccountStatsView.BindService(usageStats, filterEmail: account.Email, UsageTimeRange.Last7Days);
    }

    /// <summary>Offline constructor for smoke verification with a synthetic report.</summary>
    public DetailsWindow(AccountEntry account, UsageStatsReport syntheticReport)
    {
        InitializeComponent();
        PopulateHeaderAndQuota(account);
        AccountStatsView.RenderSyntheticReport(syntheticReport);
    }

    private void PopulateHeaderAndQuota(AccountEntry account)
    {
        var defaultAlias = Validation.DefaultAliasForEmail(account.Email);
        var hasCustomAlias = !string.IsNullOrWhiteSpace(account.Alias) &&
                             !account.Alias.Equals(account.Email, StringComparison.OrdinalIgnoreCase) &&
                             !account.Alias.Equals(defaultAlias, StringComparison.OrdinalIgnoreCase);
        EmailText.Text = hasCustomAlias ? $"{account.Email}（{account.Alias}）" : account.Email;
        Title = $"用量详情 · {account.Email}";

        var snap = account.Snapshot;
        MetaText.Text = snap is null
            ? "暂无额度快照"
            : $"{(string.IsNullOrWhiteSpace(snap.PlanTier) ? "套餐未知" : snap.PlanTier)} · 额度采集：{UiFormatting.LocalTime(snap.CapturedAt)}";
        if (snap is not null && snap.Quota.Count > 0)
        {
            BucketsGrid.ItemsSource = snap.Quota.Select(kv =>
            {
                var (text, _, _) = UiFormatting.FormatBucket(kv.Value);
                return new BucketRow(UiFormatting.BucketLabel(kv.Key), text, UiFormatting.LocalTime(kv.Value.ResetTime));
            }).ToList();
            BucketsGrid.Visibility = Visibility.Visible;
            NoQuotaText.Visibility = Visibility.Collapsed;
        }
        else
        {
            BucketsGrid.Visibility = Visibility.Collapsed;
            NoQuotaText.Visibility = Visibility.Visible;
        }
    }

    private void Tab_OnClick(object sender, RoutedEventArgs e)
    {
        var showStats = StatsTabRadio.IsChecked == true;
        AccountStatsView.Visibility = showStats ? Visibility.Visible : Visibility.Collapsed;
        QuotaPanel.Visibility = showStats ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
}
