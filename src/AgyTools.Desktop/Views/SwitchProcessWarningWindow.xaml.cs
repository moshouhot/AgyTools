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
    SwitchAndRestartAntigravityDesktop,
}

public sealed class RunningProcessRowVm
{
    public string PidText { get; init; } = "";
    public string DetailText { get; init; } = "";
    public string SourceText { get; init; } = "";
    public string TooltipText { get; init; } = "";
    public MediaBrush SourceBg { get; init; } = new SolidColorBrush(MediaColor.FromRgb(0xF2, 0xF4, 0xF7));
    public MediaBrush SourceFg { get; init; } = new SolidColorBrush(MediaColor.FromRgb(0x47, 0x54, 0x67));
}

public partial class SwitchProcessWarningWindow : Window
{
    private static readonly MediaBrush DesktopBadgeBg = Freeze(MediaColor.FromRgb(0xFF, 0xF7, 0xED));
    private static readonly MediaBrush DesktopBadgeFg = Freeze(MediaColor.FromRgb(0xC2, 0x41, 0x0C));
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

        var title = (snapshot.HasRunningAntigravityDesktop, snapshot.HasRunningAgy) switch
        {
            (true, true) => "检测到运行中的 Antigravity Desktop 与 agy.exe",
            (true, false) => "检测到运行中的 Antigravity Desktop",
            (false, true) => "检测到运行中的 agy.exe 进程",
            _ => "未检测到运行中的相关进程",
        };
        Title = title;
        TitleText.Text = title;

        var rows = new List<RunningProcessRowVm>();
        foreach (var d in snapshot.AntigravityDesktopInstances)
        {
            var startPart = d.StartTime.HasValue
                ? $"启动于 {d.StartTime.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                : "启动时间未知";
            var lsPart = d.LanguageServerPids.Count > 0 ? $" · 含 {d.LanguageServerPids.Count} 个后端" : "";
            rows.Add(new RunningProcessRowVm
            {
                PidText = $"PID {d.RootPid}",
                DetailText = $"Antigravity.exe · {startPart}{lsPart}",
                SourceText = "桌面端",
                SourceBg = DesktopBadgeBg,
                SourceFg = DesktopBadgeFg,
                TooltipText = string.IsNullOrWhiteSpace(d.ExecutablePath) ? d.Name : d.ExecutablePath,
            });
        }

        foreach (var p in snapshot.AgyProcesses)
        {
            var startPart = p.StartTime.HasValue
                ? $"启动于 {p.StartTime.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                : "启动时间未知";
            var (bg, fg) = p.IsAntigravityDesktopManaged
                ? (DesktopBadgeBg, DesktopBadgeFg)
                : p.SourceLabel == "T3 Code"
                    ? (T3BadgeBg, T3BadgeFg)
                    : (StandaloneBadgeBg, StandaloneBadgeFg);
            rows.Add(new RunningProcessRowVm
            {
                PidText = $"PID {p.Pid}",
                DetailText = $"{p.Name} · {startPart}",
                SourceText = p.SourceLabel,
                SourceBg = bg,
                SourceFg = fg,
                TooltipText = string.IsNullOrWhiteSpace(p.ExecutablePath) ? p.Name : p.ExecutablePath,
            });
        }

        if (rows.Count > 0)
        {
            SummaryText.Text = (snapshot.HasRunningAntigravityDesktop, snapshot.HasRunningAgy) switch
            {
                (true, true) =>
                    $"正准备切换到 {_targetEmail}。当前检测到 Antigravity Desktop 与 {snapshot.AgyProcesses.Count} 个 agy.exe 正在运行，" +
                    "旧进程在令牌自动续期时可能把系统默认账号写回旧账号。你仍可直接切换，或重启桌面端后再使用：",
                (true, false) =>
                    $"正准备切换到 {_targetEmail}。当前检测到 Antigravity Desktop 正在运行，" +
                    "若不重启桌面端，已打开的窗口与内置后端可能继续沿用旧账号会话或续期写回旧凭据：",
                _ =>
                    $"正准备切换到 {_targetEmail}。当前有 {snapshot.AgyProcesses.Count} 个运行中的 agy.exe 进程，" +
                    "旧进程在令牌自动续期时可能把系统默认账号写回旧账号。你仍可直接切换，或关闭旧终端后再切换：",
            };
            ProcessList.ItemsSource = rows;
            ProcessScroll.Visibility = Visibility.Visible;
            EmptyListText.Visibility = Visibility.Collapsed;
        }
        else
        {
            SummaryText.Text = $"正准备切换到 {_targetEmail}。未再检测到运行中的 Antigravity Desktop 或 agy.exe 进程。";
            ProcessList.ItemsSource = Array.Empty<RunningProcessRowVm>();
            ProcessScroll.Visibility = Visibility.Collapsed;
            EmptyListText.Visibility = Visibility.Visible;
        }

        if (snapshot.HasRunningAntigravityDesktop)
        {
            var desktopSummary = string.Join("、", snapshot.AntigravityDesktopInstances.Select(d => $"{d.Name} (PID {d.RootPid})"));
            DesktopNoticeBox.Visibility = Visibility.Visible;
            if (snapshot.CanRestartAntigravityDesktop)
            {
                DesktopNoticeText.Text =
                    $"检测到 Antigravity Desktop 正在运行：{desktopSummary}。" +
                    "选择「切换并强制重启 Antigravity Desktop」会在切号成功后强制结束 Antigravity Desktop 及其内置后端进程并重新启动（未保存的会话任务会中断）。";
                RestartDesktopButton.Visibility = Visibility.Visible;
                DirectSwitchButton.Margin = new Thickness(0, 0, 8, 0);
            }
            else
            {
                DesktopNoticeText.Text =
                    $"检测到 Antigravity Desktop 正在运行（{desktopSummary}），但未能读取其可执行文件路径，请切号后手动重启。";
                RestartDesktopButton.Visibility = Visibility.Collapsed;
                DirectSwitchButton.Margin = new Thickness(0);
            }
        }
        else
        {
            DesktopNoticeBox.Visibility = Visibility.Collapsed;
            RestartDesktopButton.Visibility = Visibility.Collapsed;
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

    private void RestartDesktop_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = SwitchProcessChoice.SwitchAndRestartAntigravityDesktop;
        DialogResult = true;
        Close();
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = SwitchProcessChoice.Cancel;
        Close();
    }
}
