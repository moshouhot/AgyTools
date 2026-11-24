using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgyTools.Core.Models;
using AgyTools.Core.Services;
using AgyTools.Desktop.Views;
using Forms = System.Windows.Forms;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using WpfButton = System.Windows.Controls.Button;
using WpfCheckBox = System.Windows.Controls.CheckBox;

namespace AgyTools.Desktop.Pages;

public sealed class ConversationRowVm
{
    public string ConversationId { get; init; } = "";
    public bool Selected { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string StateLabel { get; init; } = "";
    public MediaBrush StateBrush { get; init; } = UiFormatting.BrushMuted;
    public bool CanEditAlias => Selected;
}

public partial class TelegramPage : System.Windows.Controls.UserControl
{
    private static readonly MediaBrush BrushActive = Freeze(MediaColor.FromRgb(0x02, 0x7A, 0x48));

    private readonly StateStore _store;
    private readonly NotificationService _notify;
    private readonly Action<string> _setHostStatus;
    private readonly Func<Window?> _ownerWindow;
    private readonly bool _smoke;
    private List<DiscoveredConversation> _discovered = [];

    public TelegramPage(
        StateStore store, NotificationService notify,
        Action<string> setHostStatus, Func<Window?> ownerWindow, bool smoke = false)
    {
        InitializeComponent();
        _store = store;
        _notify = notify;
        _setHostStatus = setHostStatus;
        _ownerWindow = ownerWindow;
        _smoke = smoke;
        Reload();
    }

    private static SolidColorBrush Freeze(MediaColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public void Reload()
    {
        _discovered = _smoke
            ? [
                new DiscoveredConversation("71fa162c-6eee-4ed8-a820-9590ed3c11cf", DateTimeOffset.UtcNow.AddMinutes(-8).ToString("O"), true, "核心开发对话"),
                new DiscoveredConversation("a2b4c6d8-1111-4222-8333-444455556666", DateTimeOffset.UtcNow.AddHours(-2).ToString("O"), true, "接口调试与回归"),
              ]
            : NotificationService.DiscoverConversations(limit: 40);
        RenderView();
    }

    private void RenderView()
    {
        var doc = _store.ReadSnapshot();
        var configured = _notify.Credentials.IsConfigured();
        var enabled = doc.Preferences.TelegramEnabled;
        var ws = doc.Preferences.TelegramLastWorkspace;
        var hookInstalled = WorkspaceHookManager.IsInstalled(ws);

        if (!configured)
        {
            ModeLabel.Text = "尚未配置 Telegram 凭据";
            ModeLabel.Foreground = UiFormatting.BrushWarn;
        }
        else if (enabled)
        {
            ModeLabel.Text = "通知已开启";
            ModeLabel.Foreground = BrushActive;
        }
        else
        {
            ModeLabel.Text = "通知已暂停";
            ModeLabel.Foreground = UiFormatting.BrushMuted;
        }

        var hookNote = hookInstalled
            ? $"工作区已接入（{Path.GetFileName(ws!.TrimEnd('\\', '/'))}）"
            : "尚未接入工作区";
        CountLabel.Text = $"已勾选 {doc.Bindings.Count} 个对话 · {hookNote}";

        IntegrationButton.Content = hookInstalled ? "更新工作区接入" : "接入工作区";
        PauseButton.Content = enabled ? "暂停通知" : "开启通知";
        TestSendButton.IsEnabled = configured;

        var query = (SearchBox.Text ?? "").Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;

        var bindings = doc.Bindings.ToDictionary(b => b.Conversation, b => b.Alias, StringComparer.OrdinalIgnoreCase);
        var rows = new List<ConversationRowVm>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in _discovered)
        {
            seen.Add(item.ConversationId);
            var isBound = bindings.TryGetValue(item.ConversationId, out var alias);
            var title = isBound && !string.IsNullOrWhiteSpace(alias)
                ? alias
                : (string.IsNullOrWhiteSpace(item.Title) ? $"对话 {item.ConversationId[..8]}" : item.Title);
            var subtitle = $"{item.ConversationId[..8]}… · {UiFormatting.LocalTime(item.UpdatedAt)}";
            rows.Add(new ConversationRowVm
            {
                ConversationId = item.ConversationId,
                Selected = isBound,
                Title = title,
                Subtitle = subtitle,
                StateLabel = isBound ? "已开启" : "未开启",
                StateBrush = isBound ? BrushActive : UiFormatting.BrushMuted,
            });
        }

        // Also include any bound conversations not in recent brain folders
        foreach (var b in doc.Bindings)
        {
            if (seen.Contains(b.Conversation)) continue;
            rows.Insert(0, new ConversationRowVm
            {
                ConversationId = b.Conversation,
                Selected = true,
                Title = b.Alias,
                Subtitle = $"{b.Conversation[..8]}… · 已手动添加",
                StateLabel = "已开启",
                StateBrush = BrushActive,
            });
        }

        if (!string.IsNullOrEmpty(query))
        {
            rows = rows.Where(r =>
                r.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.ConversationId.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        ConversationList.ItemsSource = rows;
        EmptyListCard.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConversationList.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenSettings_OnClick(object sender, RoutedEventArgs e)
    {
        var win = new TelegramSettingsWindow(_store, _notify) { Owner = _ownerWindow() };
        win.ShowDialog();
        if (win.Changed)
        {
            _setHostStatus("Telegram 设置已更新。");
            RenderView();
        }
    }

    private void Integration_OnClick(object sender, RoutedEventArgs e)
    {
        var ws = _store.ReadSnapshot().Preferences.TelegramLastWorkspace;
        if (string.IsNullOrWhiteSpace(ws) || !Directory.Exists(ws))
        {
            using var dlg = new Forms.FolderBrowserDialog { Description = "选择要接入 Telegram 通知的工作区目录" };
            if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
            ws = dlg.SelectedPath;
        }
        try
        {
            var plan = WorkspaceHookManager.PlanInstall(ws, _store.Paths.RootDirectory);
            var target = plan["target"]!.GetValue<string>();
            var existed = plan["existed"]!.GetValue<bool>();
            var summary = $"目标文件：\n{target}\n\n" +
                          (existed ? "原文件存在：写入前将自动备份，并保留其他配置。\n\n" : "将新建该工作区的 hooks.json。\n\n") +
                          "确定接入吗？";
            if (StyledDialogWindow.Show(_ownerWindow(), summary, "接入工作区通知",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            WorkspaceHookManager.ApplyInstall(ws, _store.Paths.RootDirectory);
            _store.Mutate(d => d.Preferences.TelegramLastWorkspace = ws);
            _setHostStatus("工作区通知已接入。");
            RenderView();
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), ex.Message, "接入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ToggleEnabled_OnClick(object sender, RoutedEventArgs e)
    {
        var next = !_store.ReadSnapshot().Preferences.TelegramEnabled;
        _store.Mutate(d => d.Preferences.TelegramEnabled = next);
        _setHostStatus(next ? "已开启 Telegram 通知。" : "已暂停 Telegram 通知。");
        RenderView();
    }

    private async void SendTest_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_notify.Credentials.IsConfigured())
        {
            OpenSettings_OnClick(sender, e);
            return;
        }
        TestSendButton.IsEnabled = false;
        _setHostStatus("正在发送测试通知…");
        try
        {
            var res = await _notify.SendTestAsync(send: true);
            var id = res["message_id"]?.GetValue<long>();
            _setHostStatus($"测试通知已送达（message_id={id}）。");
            StyledDialogWindow.Show(_ownerWindow(), $"Telegram 测试通知已送达。\nmessage_id: {id}", "发送成功");
        }
        catch (DomainException ex)
        {
            _setHostStatus("测试通知未送达：" + ex.Message);
            StyledDialogWindow.Show(_ownerWindow(), ex.Message, "发送失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            TestSendButton.IsEnabled = _notify.Credentials.IsConfigured();
        }
    }

    private void ConversationCheck_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfCheckBox { Tag: string cid } cb) return;
        var wantOn = cb.IsChecked == true;
        if (wantOn)
        {
            var disc = _discovered.FirstOrDefault(d => d.ConversationId.Equals(cid, StringComparison.OrdinalIgnoreCase));
            var defaultAlias = !string.IsNullOrWhiteSpace(disc?.Title) ? disc!.Title : $"对话 {cid[..8]}";
            if (defaultAlias.Length > 32) defaultAlias = defaultAlias[..32];
            try
            {
                _store.BindConversation(cid, defaultAlias);
                _setHostStatus($"已开启对话通知：{defaultAlias}");
            }
            catch (DomainException ex)
            {
                StyledDialogWindow.Show(_ownerWindow(), ex.Message, "开启失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        else
        {
            _store.UnbindConversation(cid);
            _setHostStatus($"已关闭对话 {cid[..8]}… 的通知。");
        }
        RenderView();
    }

    private void EditAlias_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfButton { Tag: string cid }) return;
        var current = _store.ReadSnapshot().Bindings.FirstOrDefault(b => b.Conversation.Equals(cid, StringComparison.OrdinalIgnoreCase))?.Alias ?? "";
        var next = StyledDialogWindow.PromptText(_ownerWindow(), "修改通知别名", "在 Telegram 通知中显示的对话名称：", current);
        if (next is null) return;
        try
        {
            _store.BindConversation(cid, next);
            _setHostStatus("对话别名已更新。");
            RenderView();
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), ex.Message, "修改失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BindManual_OnClick(object sender, RoutedEventArgs e)
    {
        var cid = StyledDialogWindow.PromptText(_ownerWindow(), "手动添加对话", "请输入对话 ID（UUID）：");
        if (cid is null) return;
        var alias = StyledDialogWindow.PromptText(_ownerWindow(), "设置通知名称", "在 Telegram 通知中显示的名称：", "主任务");
        if (alias is null) return;
        try
        {
            _store.BindConversation(cid, alias);
            _setHostStatus("已添加对话通知。");
            RenderView();
        }
        catch (DomainException ex)
        {
            StyledDialogWindow.Show(_ownerWindow(), UiFormatting.ErrorText(ex.Code, ex.Message), "添加失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RefreshRecent_OnClick(object sender, RoutedEventArgs e)
    {
        Reload();
        _setHostStatus("已刷新最近对话列表。");
    }

    private void SearchBox_OnTextChanged(object sender, TextChangedEventArgs e) => RenderView();
}
