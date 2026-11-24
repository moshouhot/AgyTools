using System.Windows;
using AgyTools.Core.Models;
using AgyTools.Core.Services;
using Forms = System.Windows.Forms;

namespace AgyTools.Desktop.Views;

public partial class TelegramSettingsWindow : Window
{
    private readonly StateStore _store;
    private readonly NotificationService _notify;
    public bool Changed { get; private set; }

    public TelegramSettingsWindow(StateStore store, NotificationService notify)
    {
        InitializeComponent();
        _store = store;
        _notify = notify;
        Reload();
    }

    private void Reload()
    {
        var doc = _store.ReadSnapshot();
        WorkspaceBox.Text = doc.Preferences.TelegramLastWorkspace ?? "";
        var configured = _notify.Credentials.IsConfigured();
        CredStateText.Text = configured ? "已配置" : "尚未配置";
        ClearCredsButton.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            var (_, chat) = _notify.Credentials.LoadStored();
            if (!string.IsNullOrEmpty(chat) && string.IsNullOrEmpty(ChatIdBox.Text))
                ChatIdBox.Text = chat;
        }
        catch { }
    }

    private void SaveCreds_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var tok = BotTokenBox.Password;
            if (string.IsNullOrWhiteSpace(tok))
            {
                var (oldTok, _) = _notify.Credentials.LoadStored();
                tok = oldTok;
            }
            _notify.Credentials.Save(tok, ChatIdBox.Text);
            BotTokenBox.Password = "";
            Changed = true;
            Reload();
            StyledDialogWindow.Show(this, "Telegram 凭据已保存。", "保存成功");
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(this, ex.Message, "凭据无效", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ClearCreds_OnClick(object sender, RoutedEventArgs e)
    {
        if (StyledDialogWindow.Show(this, "确定清除本机保存的 Telegram 凭据？", "清除凭据",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        _notify.Credentials.Clear();
        BotTokenBox.Password = "";
        ChatIdBox.Text = "";
        Changed = true;
        Reload();
    }

    private void BrowseWorkspace_OnClick(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog { Description = "选择要接入 Telegram 通知的工作区目录" };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            WorkspaceBox.Text = dlg.SelectedPath;
            _store.Mutate(d => d.Preferences.TelegramLastWorkspace = dlg.SelectedPath);
            Changed = true;
        }
    }

    private void InstallHook_OnClick(object sender, RoutedEventArgs e)
    {
        var ws = WorkspaceBox.Text.Trim();
        try
        {
            var plan = WorkspaceHookManager.PlanInstall(ws, _store.Paths.RootDirectory);
            var target = plan["target"]!.GetValue<string>();
            var existed = plan["existed"]!.GetValue<bool>();
            var summary = $"目标文件：\n{target}\n\n" +
                          (existed ? "原文件存在：写入前将自动备份，并完整保留其他钩子。\n\n" : "将新建该工作区的 hooks.json。\n\n") +
                          "确定写入吗？";
            if (StyledDialogWindow.Show(this, summary, "确认安装通知接入",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            var res = WorkspaceHookManager.ApplyInstall(ws, _store.Paths.RootDirectory);
            _store.Mutate(d => d.Preferences.TelegramLastWorkspace = ws);
            Changed = true;
            var bak = res["backup"]?.GetValue<string>();
            StyledDialogWindow.Show(this,
                $"已写入：{res["target"]}" + (string.IsNullOrEmpty(bak) ? "" : $"\n原文件已备份至：{bak}"),
                "接入成功");
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(this, ex.Message, "接入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UninstallHook_OnClick(object sender, RoutedEventArgs e)
    {
        var ws = WorkspaceBox.Text.Trim();
        try
        {
            if (StyledDialogWindow.Show(this,
                    $"仅移除 {ws}\\.agents\\hooks.json 中的 AGY 工具箱通知钩子？\n其他配置将完整保留。",
                    "撤销通知接入", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            var res = WorkspaceHookManager.ApplyUninstall(ws);
            Changed = true;
            var removed = res["removed"]?.GetValue<bool>() == true;
            StyledDialogWindow.Show(this,
                removed ? $"已从 {res["target"]} 移除通知钩子。" : "该工作区未安装此通知钩子。",
                "撤销结果");
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(this, ex.Message, "撤销失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();
}
