using AgyTools.Core.Models;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace AgyTools.Desktop;

public sealed class HostTray : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Drawing.Icon _image;

    public HostTray(Action<string> showPage, Action refreshNow, Action exitApp)
    {
        foreach (var (label, page) in new[]
        {
            ("打开工具箱", ""),
            ("账户管理", "accounts"),
            ("版本更新", "updates"),
            ("Telegram", "telegram"),
            ("设置", "settings"),
        })
        {
            _menu.Items.Add(label, null, (_, _) => showPage(page));
        }
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("立即刷新当前额度", null, (_, _) => refreshNow());
        _menu.Items.Add("退出工具箱", null, (_, _) => exitApp());

        using var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/AgyTools;component/Assets/agy.ico"))!.Stream;
        using var loaded = new Drawing.Icon(stream);
        _image = new Drawing.Icon(loaded, loaded.Size);
        _icon = new Forms.NotifyIcon
        {
            Icon = _image,
            Text = $"AGY 工具箱 v{AppConstants.Version}",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) showPage(""); };
        _icon.BalloonTipClicked += (_, _) => showPage("");
    }

    public void ShowToast(string title, string message, bool warning = false) =>
        _icon.ShowBalloonTip(5000, title, message, warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _image.Dispose();
    }
}
