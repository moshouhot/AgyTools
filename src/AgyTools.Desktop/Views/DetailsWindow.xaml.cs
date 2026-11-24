using System.Windows;
using AgyTools.Core.Models;

namespace AgyTools.Desktop.Views;

public partial class DetailsWindow : Window
{
    public sealed record BucketRow(string Name, string Remaining, string ResetTime);

    public DetailsWindow(AccountEntry account)
    {
        InitializeComponent();
        EmailText.Text = string.IsNullOrWhiteSpace(account.Alias) ? account.Email : $"{account.Alias}（{account.Email}）";
        var snap = account.Snapshot;
        MetaText.Text = snap is null
            ? "暂无额度快照"
            : $"{(string.IsNullOrWhiteSpace(snap.PlanTier) ? "套餐未知" : snap.PlanTier)} · 采集时间：{UiFormatting.LocalTime(snap.CapturedAt)}";
        if (snap is not null)
        {
            BucketsGrid.ItemsSource = snap.Quota.Select(kv =>
            {
                var (text, _, _) = UiFormatting.FormatBucket(kv.Value);
                return new BucketRow(UiFormatting.BucketLabel(kv.Key), text, UiFormatting.LocalTime(kv.Value.ResetTime));
            }).ToList();
        }
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
}
