using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using AgyTools.Core.Models;
using AgyTools.Core.Services;
using WpfClipboard = System.Windows.Clipboard;
using WpfKey = System.Windows.Input.Key;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace AgyTools.Desktop.Views;

public partial class LoginWindow : Window
{
    private readonly IAgyCliService _cli;
    private readonly ProfileService _profiles;
    private readonly QueryInterval _interval;
    private readonly string? _selectedCli;
    private readonly string? _expectedEmail;
    private readonly CancellationTokenSource _cts = new();
    private TaskCompletionSource<string>? _codeTcs;
    private string? _authUrl;
    private Dictionary<string, string> _initialVersions = new(StringComparer.OrdinalIgnoreCase);

    public QueryObservation? SavedObservation { get; private set; }

    public LoginWindow(IAgyCliService cli, ProfileService profiles, QueryInterval interval, string? selectedCli, string? expectedEmail = null)
    {
        InitializeComponent();
        _cli = cli;
        _profiles = profiles;
        _interval = interval;
        _selectedCli = selectedCli;
        _expectedEmail = string.IsNullOrWhiteSpace(expectedEmail) ? null : Validation.NormalizeEmail(expectedEmail);
        if (_expectedEmail is not null)
        {
            Title = "重新登录账号";
            HeaderTitle.Text = $"重新登录：{_expectedEmail}";
            HeaderSubtitle.Text = "在隔离临时环境中重新授权并更新此账号档案，不会退出或切换当前默认账号。";
            SubmitButton.Content = "确认授权并更新";
        }
        _initialVersions = profiles.Store.ReadSnapshot().Profiles
            .ToDictionary(kv => kv.Key, kv => kv.Value.Active, StringComparer.OrdinalIgnoreCase);
    }

    private async void Window_OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var (obs, payload) = await _cli.AuthorizeIsolatedLoginAsync(
                _selectedCli,
                _profiles.Store,
                _interval,
                (url, ct) => WaitForUserCodeAsync(url, ct),
                ev => Dispatcher.Invoke(() => OnProgress(ev)),
                _expectedEmail,
                _cts.Token);

            var existed = _initialVersions.TryGetValue(payload.Email, out var prevIdent);
            _profiles.SaveProfile(
                payload,
                expectedActiveIdent: existed ? prevIdent : null,
                expectedAbsent: !existed,
                observation: obs);

            SavedObservation = obs;
            var needVerify = obs.QuotaError is "usage_verification_required" or "usage_ineligible";
            StatusText.Text = needVerify
                ? "登录已保存，需在 AGY 中处理"
                : _expectedEmail is not null ? "重新登录成功，档案已更新" : "登录成功，账号已保存";
            HintText.Text = $"{obs.Email}\n当前默认账号未改变。" + (obs.QuotaReady
                ? "额度已同步。"
                : needVerify
                    ? "请先通过 AGY 正常登录一次这个账号，完成官方提示后回来刷新额度。"
                    : "首次额度暂未获取，关闭此窗口后会自动按间隔重试。");
            UrlPanel.Visibility = Visibility.Collapsed;
            CodePanel.Visibility = Visibility.Collapsed;
            SubmitButton.Visibility = Visibility.Collapsed;
            PasteSubmitButton.Visibility = Visibility.Collapsed;
            CancelButton.Content = "完成";
            CancelButton.Style = (Style)FindResource("PrimaryButton");
        }
        catch (DomainException ex) when (ex.Code == "login_cancelled")
        {
            Close();
        }
        catch (DomainException ex)
        {
            ShowError(UiFormatting.ErrorText(ex.Code, ex.Message));
        }
        catch (Exception ex)
        {
            ShowError("登录未完成：" + SafeLogger.Redact(ex.Message));
        }
    }

    private Task<string> WaitForUserCodeAsync(string url, CancellationToken ct)
    {
        _codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => _codeTcs.TrySetCanceled(ct));
        Dispatcher.Invoke(() =>
        {
            _authUrl = url;
            UrlBox.Text = url;
            UrlPanel.Visibility = Visibility.Visible;
            CodePanel.Visibility = Visibility.Visible;
            SubmitButton.Visibility = Visibility.Visible;
            PasteSubmitButton.Visibility = Visibility.Visible;
            StatusText.Text = "请在浏览器中完成 Google 授权";
            HintText.Text = _expectedEmail is not null
                ? $"点击「打开登录页」选择 {_expectedEmail}，授权完成后粘贴授权码或完整回调地址。"
                : "点击「打开登录页」选择要添加的 Google 账号，授权完成后粘贴授权码或完整回调地址。";
            SecretCodeBox.Focus();
        });
        return _codeTcs.Task;
    }

    private void OnProgress(LoginProgressEvent ev)
    {
        switch (ev.Kind)
        {
            case "verifying":
            case "checking":
                StatusText.Text = "正在核对身份并保存账号…";
                HintText.Text = "正在由官方 CLI 独立核对邮箱与额度，不改变当前默认账号。";
                SubmitButton.IsEnabled = false;
                PasteSubmitButton.IsEnabled = false;
                break;
            case "waiting":
                StatusText.Text = "正在等待查询间隔…";
                HintText.Text = $"查询间隔等待约 {Math.Ceiling(ev.WaitSeconds ?? 1)} 秒，完成后自动核对并保存。";
                break;
        }
    }

    private void ShowError(string message)
    {
        StatusText.Text = _expectedEmail is not null ? "未能更新账号" : "未能添加账号";
        HintText.Text = message;
        UrlPanel.Visibility = Visibility.Collapsed;
        CodePanel.Visibility = Visibility.Collapsed;
        SubmitButton.Visibility = Visibility.Collapsed;
        PasteSubmitButton.Visibility = Visibility.Collapsed;
        CancelButton.Content = "关闭";
    }

    private string CurrentCode() => (ShowCodeCheck.IsChecked == true ? PlainCodeBox.Text : SecretCodeBox.Password).Trim();

    private void ToggleMask_OnChanged(object sender, RoutedEventArgs e)
    {
        if (ShowCodeCheck.IsChecked == true)
        {
            PlainCodeBox.Text = SecretCodeBox.Password;
            SecretCodeBox.Visibility = Visibility.Collapsed;
            PlainCodeBox.Visibility = Visibility.Visible;
            PlainCodeBox.Focus();
        }
        else
        {
            SecretCodeBox.Password = PlainCodeBox.Text;
            PlainCodeBox.Visibility = Visibility.Collapsed;
            SecretCodeBox.Visibility = Visibility.Visible;
            SecretCodeBox.Focus();
        }
    }

    private void SubmitCode(string raw)
    {
        var value = raw.Trim();
        if (string.IsNullOrEmpty(value))
        {
            HintText.Text = "请先粘贴授权码或授权完成后的完整地址。";
            return;
        }
        SecretCodeBox.Password = string.Empty;
        PlainCodeBox.Text = string.Empty;
        SubmitButton.IsEnabled = false;
        PasteSubmitButton.IsEnabled = false;
        _codeTcs?.TrySetResult(value);
    }

    private void Submit_OnClick(object sender, RoutedEventArgs e) => SubmitCode(CurrentCode());

    private void PasteSubmit_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var clip = WpfClipboard.GetText()?.Trim() ?? "";
            if (string.IsNullOrEmpty(clip))
            {
                HintText.Text = "剪贴板为空，请先复制授权码或回调地址。";
                return;
            }
            SubmitCode(clip);
        }
        catch
        {
            HintText.Text = "剪贴板暂不可用，请手动粘贴到输入框。";
        }
    }

    private void CodeBox_OnKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == WpfKey.Enter && SubmitButton.IsEnabled)
        {
            e.Handled = true;
            SubmitCode(CurrentCode());
        }
    }

    private void CopyUrl_OnClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_authUrl) && AgyCliService.IsAllowedAuthorizationUrl(_authUrl))
        {
            try { WpfClipboard.SetText(_authUrl); HintText.Text = "已复制官方登录链接。"; }
            catch { HintText.Text = "剪贴板暂不可用，请从上方文本框手动复制。"; }
        }
    }

    private void OpenUrl_OnClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_authUrl) && AgyCliService.IsAllowedAuthorizationUrl(_authUrl))
        {
            try { Process.Start(new ProcessStartInfo(_authUrl) { UseShellExecute = true }); }
            catch { HintText.Text = "未能自动打开浏览器，请点击「复制链接」后手动打开。"; }
        }
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => Close();

    private void Window_OnClosing(object? sender, CancelEventArgs e)
    {
        SecretCodeBox.Password = string.Empty;
        PlainCodeBox.Text = string.Empty;
        _cts.Cancel();
        _codeTcs?.TrySetCanceled();
        _cts.Dispose();
    }
}
