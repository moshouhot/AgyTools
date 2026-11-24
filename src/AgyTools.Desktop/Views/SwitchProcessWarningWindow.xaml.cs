using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AgyTools.Core.Services;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;

namespace AgyTools.Desktop.Views;

public enum SwitchProcessChoice
{
    Cancel,
    SwitchDirectly,
    SwitchAndRestartT3Code,
}

public sealed class RunningAgyRowVm
{
    public string PidText { get; init; } = "";
    public string StartTimeText { get; init; } = "";
    public string SourceText { get; init; } = "";
    public string TooltipText { get; init; } = "";
    public MediaBrush SourceBg { get; init; } = new SolidColorBrush(MediaColor.FromRgb(0xF2, 0xF4, 0xF7));
    public MediaBrush SourceFg { get; init; } = new SolidColorBrush(MediaColor.FromRgb(0x47, 0x54, 0x67));
}

public partial class SwitchProcessWarningWindow : Window
{
    private static readonly MediaBrush T3BadgeBg = Freeze(MediaColor.FromRgb(0xEA, 0xF2, 0xFF));
    private static readonly MediaBrush T3BadgeFg = Freeze(MediaColor.FromRgb(0x1D, 0x4E, 0xD8));
    private static readonly MediaBrush StandaloneBadgeBg = Freeze(MediaColor.FromRgb(0xF2, 0xF4, 0xF7));
    private static readonly MediaBrush StandaloneBadgeFg = Freeze(MediaColor.FromRgb(0x47, 0x54, 0x67));

    private readonly string _targetEmail;
    private readonly Func<SwitchProcessSnapshot>? _recheckProvider;
    private bool _rechecking;

    public SwitchProcessChoice Choice { get; private set; } = SwitchProcessChoice.Cancel;
    public SwitchProcessSnapshot LatestSnapshot { get; private set; }

    public SwitchProcessWarningWindow(
        string targetEmail,
        SwitchProcessSnapshot snapshot,
        Func<SwitchProcessSnapshot>? recheckProvider = null)
    {
        InitializeComponent();
        _targetEmail = targetEmail;
        _recheckProvider = recheckProvider;
        LatestSnapshot = snapshot;
        Title = "检测到运行中的 agy.exe 进程";
        if (_recheckProvider is null)
            RecheckButton.Visibility = Visibility.Collapsed;
        ApplySnapshot(snapshot);
    }

    private static SolidColorBrush Freeze(MediaColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void ApplySnapshot(SwitchProcessSnapshot snapshot)
    {
        LatestSnapshot = snapshot;

        if (snapshot.HasRunningAgy)
        {
            SummaryText.Text =
                $"正准备切换到 {_targetEmail}。当前有 {snapshot.AgyProcesses.Count} 个运行中的 agy.exe 进程，" +
                "旧进程在令牌自动续期时可能把系统默认账号写回旧账号。你仍可直接切换，或关闭旧终端后再切换：";
            var rows = snapshot.AgyProcesses.Select(p => new RunningAgyRowVm
            {
                PidText = $"PID {p.Pid}",
                StartTimeText = p.StartTime.HasValue
                    ? $"启动于 {p.StartTime.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                    : "启动时间未知",
                SourceText = p.IsT3CodeManaged ? "T3 Code" : "独立终端",
                SourceBg = p.IsT3CodeManaged ? T3BadgeBg : StandaloneBadgeBg,
                SourceFg = p.IsT3CodeManaged ? T3BadgeFg : StandaloneBadgeFg,
                TooltipText = string.IsNullOrWhiteSpace(p.ExecutablePath) ? p.Name : p.ExecutablePath,
            }).ToList();
            ProcessList.ItemsSource = rows;
            ProcessScroll.Visibility = Visibility.Visible;
            EmptyListText.Visibility = Visibility.Collapsed;
        }
        else
        {
            SummaryText.Text = $"正准备切换到 {_targetEmail}。未再检测到运行中的 agy.exe 进程。";
            ProcessList.ItemsSource = Array.Empty<RunningAgyRowVm>();
            ProcessScroll.Visibility = Visibility.Collapsed;
            EmptyListText.Visibility = Visibility.Visible;
        }

        if (snapshot.HasRunningT3Code)
        {
            var t3Summary = string.Join("、", snapshot.T3CodeInstances.Select(t => $"{t.Name} (PID {t.RootPid})"));
            T3NoticeBox.Visibility = Visibility.Visible;
            if (snapshot.CanRestartT3Code)
            {
                T3NoticeText.Text =
                    $"检测到 T3 Code 正在运行：{t3Summary}。" +
                    "选择「切换并强制重启 T3 Code」会在切号成功后强制结束 T3 Code 及其托管的 agy 进程并重新启动（进行中的会话任务会中断）。";
                RestartT3Button.Visibility = Visibility.Visible;
                DirectSwitchButton.Margin = new Thickness(0, 0, 8, 0);
            }
            else
            {
                T3NoticeText.Text =
                    $"检测到 T3 Code 正在运行（{t3Summary}），但未能读取其可执行文件路径，请切号后手动重启 T3 Code。";
                RestartT3Button.Visibility = Visibility.Collapsed;
                DirectSwitchButton.Margin = new Thickness(0);
            }
        }
        else
        {
            T3NoticeBox.Visibility = Visibility.Collapsed;
            RestartT3Button.Visibility = Visibility.Collapsed;
            DirectSwitchButton.Margin = new Thickness(0);
        }
    }

    private async void Recheck_OnClick(object sender, RoutedEventArgs e)
    {
        if (_rechecking || _recheckProvider is null) return;
        _rechecking = true;
        RecheckButton.IsEnabled = false;
        RecheckButton.Content = "检测中…";
        try
        {
            var fresh = await Task.Run(_recheckProvider);
            ApplySnapshot(fresh);
        }
        finally
        {
            _rechecking = false;
            RecheckButton.IsEnabled = true;
            RecheckButton.Content = "重新检测";
        }
    }

    private void Header_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void DirectSwitch_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = SwitchProcessChoice.SwitchDirectly;
        DialogResult = true;
        Close();
    }

    private void RestartT3_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = SwitchProcessChoice.SwitchAndRestartT3Code;
        DialogResult = true;
        Close();
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = SwitchProcessChoice.Cancel;
        Close();
    }
}
