using System.Windows;
using AgyTools.Core.Services;

namespace AgyTools.Desktop.Views;

public partial class UsageStatsWindow : Window
{
    public UsageStatsWindow(UsageStatsService usageStats)
    {
        InitializeComponent();
        StatsView.BindService(usageStats, filterEmail: null, UsageTimeRange.Last7Days);
    }

    /// <summary>Offline constructor for smoke verification with a synthetic report.</summary>
    public UsageStatsWindow(UsageStatsReport syntheticReport)
    {
        InitializeComponent();
        StatsView.RenderSyntheticReport(syntheticReport);
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
}
