using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using AgyTools.Core.Models;
using AgyTools.Core.Services;
using AgyTools.Desktop.Views;
using MediaColor = System.Windows.Media.Color;
using WpfOpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace AgyTools.Desktop.Pages;

public partial class UpdatesPage : System.Windows.Controls.UserControl
{
    private readonly StateStore _store;
    private readonly IAgyCliService _cli;
    private readonly UpdaterService _updater;
    private readonly SafeLogger _logger;
    private readonly Action<string> _setHostStatus;
    private readonly Func<Window?> _ownerWindow;
    private readonly Func<bool> _isAccountBusy;
    private readonly bool _smoke;
    private bool _busy;
    private CliProbeResult? _lastProbe;

    public UpdatesPage(
        StateStore store, IAgyCliService cli, UpdaterService updater, SafeLogger logger,
        Action<string> setHostStatus, Func<Window?> ownerWindow, Func<bool> isAccountBusy, bool smoke = false)
    {
        InitializeComponent();
        _store = store;
        _cli = cli;
        _updater = updater;
        _logger = logger;
        _setHostStatus = setHostStatus;
        _ownerWindow = ownerWindow;
        _isAccountBusy = isAccountBusy;
        _smoke = smoke;
        RenderLastUpdate();
    }

    public async Task OnActivatedAsync()
    {
        RenderLastUpdate();
        if (_lastProbe is null && !_busy && !_smoke)
            await ProbeVersionAsync();
    }

    public void SetSmokeVersion(string version, string path, bool verified)
    {
        _lastProbe = new CliProbeResult(path, version);
        VersionText.Text = version;
        CliPathText.Text = path;
        UpdateBadge(version, verified);
    }

    private void UpdateBadge(string version, bool verified)
    {
        var builtin = AgyCliService.BuiltinVerifiedVersions.Contains(version);
        CompatBadgeText.Text = builtin ? "内置已验证" : verified ? "本机自检已通过" : "尚未验证兼容";
        CompatBadge.Background = new SolidColorBrush(verified ? MediaColor.FromRgb(0xEC, 0xFD, 0xF3) : MediaColor.FromRgb(0xFF, 0xF7, 0xE6));
        CompatBadgeText.Foreground = new SolidColorBrush(verified ? MediaColor.FromRgb(0x02, 0x7A, 0x48) : MediaColor.FromRgb(0x8A, 0x5A, 0x00));
    }

    private void RenderLastUpdate()
    {
        var prefs = _store.ReadSnapshot().Preferences;
        ResetCliButton.Visibility = string.IsNullOrEmpty(prefs.SelectedCliPath) ? Visibility.Collapsed : Visibility.Visible;
        var rec = prefs.LastUpdate;
        if (rec is null)
        {
            LastUpdateSummary.Visibility = Visibility.Collapsed;
            LastUpdateOutput.Visibility = Visibility.Collapsed;
            return;
        }
        var label = rec.Status switch
        {
            "updated" => $"已升级：{rec.Before} → {rec.After}",
            "unchanged" => $"已是最新或版本未变（{rec.After}）",
            "busy" => $"已中止：检测到运行中的 AGY 进程（PID: {string.Join(", ", rec.RunningPids ?? [])}）",
            "failed" => $"更新失败（退出码 {rec.ExitCode}）",
            "unknown" => "更新结果待核实（超时或无法回读版本）",
            _ => rec.Status,
        };
        LastUpdateSummary.Text = $"上次更新记录（{UiFormatting.LocalTime(rec.Timestamp)}）：{label}";
        LastUpdateSummary.Visibility = Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(rec.Output))
        {
            LastUpdateOutput.Text = rec.Output;
            LastUpdateOutput.Visibility = Visibility.Visible;
        }
        else
        {
            LastUpdateOutput.Visibility = Visibility.Collapsed;
        }
    }

    private void SetButtonsEnabled(bool enabled)
    {
        ProbeButton.IsEnabled = enabled;
        CompatButton.IsEnabled = enabled;
        ChooseCliButton.IsEnabled = enabled;
        ResetCliButton.IsEnabled = enabled;
        RunUpdateButton.IsEnabled = enabled;
    }

    public async Task ProbeVersionAsync()
    {
        if (_busy) return;
        _busy = true;
        SetButtonsEnabled(false);
        VersionText.Text = "读取中…";
        try
        {
            var cliPath = _store.ReadSnapshot().Preferences.SelectedCliPath;
            var res = await _cli.ProbeAsync(cliPath);
            _lastProbe = res;
            VersionText.Text = res.Version;
            CliPathText.Text = res.Path;
            UpdateBadge(res.Version, _cli.IsVersionVerified(res, _store));
            _setHostStatus($"本机 AGY CLI：{res.Version}");
        }
        catch (DomainException ex)
        {
            _lastProbe = null;
            VersionText.Text = "未检测到";
            CliPathText.Text = UiFormatting.ErrorText(ex.Code, ex.Message);
            CompatBadgeText.Text = "不可用";
            CompatBadge.Background = new SolidColorBrush(MediaColor.FromRgb(0xFE, 0xF2, 0xF2));
            CompatBadgeText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0xB4, 0x23, 0x18));
        }
        finally
        {
            _busy = false;
            SetButtonsEnabled(true);
            RenderLastUpdate();
        }
    }

    private async void Probe_OnClick(object sender, RoutedEventArgs e) => await ProbeVersionAsync();

    private async void VerifyCompat_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        SetButtonsEnabled(false);
        _setHostStatus("正在空目录中执行只读隔离自检…");
        try
        {
            var cliPath = _store.ReadSnapshot().Preferences.SelectedCliPath;
            var res = await _cli.VerifyVersionCompatibilityAsync(cliPath, _store);
            _lastProbe = res;
            VersionText.Text = res.Version;
            CliPathText.Text = res.Path;
            UpdateBadge(res.Version, true);
            _setHostStatus($"AGY {res.Version} 已通过隔离兼容性自检。");
            StyledDialogWindow.Show(_ownerWindow(), $"AGY {res.Version} 已通过空目录文件后端与登录入口只读自检。", "兼容性自检通过");
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "兼容性自检未通过", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _busy = false;
            SetButtonsEnabled(true);
        }
    }

    private async void ChooseCli_OnClick(object sender, RoutedEventArgs e)
    {
        var dlg = new WpfOpenFileDialog { Title = "选择已安装的 agy.exe", Filter = "AGY CLI (agy.exe)|agy.exe" };
        if (dlg.ShowDialog(_ownerWindow()) != true) return;
        try
        {
            var path = _cli.LocateAgy(dlg.FileName);
            _store.Mutate(doc => doc.Preferences.SelectedCliPath = path);
            await ProbeVersionAsync();
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "路径无效", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ResetCli_OnClick(object sender, RoutedEventArgs e)
    {
        _store.Mutate(doc => doc.Preferences.SelectedCliPath = null);
        await ProbeVersionAsync();
    }

    private async void RunUpdate_OnClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _isAccountBusy())
        {
            StyledDialogWindow.Show(_ownerWindow(), "请等待正在进行的账号操作完成后再执行更新。", "操作繁忙", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        CliProbeResult info;
        try { info = await _cli.ProbeAsync(_store.ReadSnapshot().Preferences.SelectedCliPath); }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "无法更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var running = _updater.GetRunningProcesses(info.Path);
        if (running.Count > 0)
        {
            StyledDialogWindow.Show(
                _ownerWindow(),
                $"检测到 {running.Count} 个运行中的 agy.exe 进程（PID: {string.Join(", ", running.Select(r => r.Pid))}）。\n\n请先保存工作并手动退出这些 AGY 终端，再重试更新。",
                "存在运行中的 AGY 终端", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (StyledDialogWindow.Show(
                _ownerWindow(),
                $"将使用以下 CLI 执行官方 `agy update`：\n{info.Path}\n当前版本：{info.Version}\n\n确定继续吗？",
                "确认执行官方更新", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        _busy = true;
        SetButtonsEnabled(false);
        _setHostStatus("正在执行官方 `agy update`…");
        try
        {
            var rec = await _updater.RunOfficialUpdateAsync(info.Path);
            RenderLastUpdate();
            await ProbeVersionAsync();
            _setHostStatus(rec.Status == "updated" ? $"已更新：{rec.Before} → {rec.After}" : $"更新结束（{rec.Status}）");
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "更新未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _busy = false;
            SetButtonsEnabled(true);
            RenderLastUpdate();
        }
    }

    private void ReleaseNotes_OnClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(AppConstants.ReleaseNotesUrl) { UseShellExecute = true }); } catch { }
    }

    private void OpenLogs_OnClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_logger.LogsDirectory);
        try { Process.Start(new ProcessStartInfo(_logger.LogsDirectory) { UseShellExecute = true }); } catch { }
    }
}
