using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;

namespace AgyTools.Desktop.Views;

public partial class StyledDialogWindow : Window
{
    public MessageBoxResult Result { get; private set; } = MessageBoxResult.Cancel;
    public string InputText => InputBox.Text;

    public StyledDialogWindow()
    {
        InitializeComponent();
    }

    public static MessageBoxResult Show(
        Window? owner, string message, string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.Information,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var dlg = new StyledDialogWindow();
        if (owner is not null && owner.IsLoaded && owner.IsVisible)
            dlg.Owner = owner;
        else
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.Configure(message, title, buttons, icon, defaultResult);
        dlg.ShowDialog();
        return dlg.Result;
    }

    public static string? PromptText(Window? owner, string title, string message, string initialValue = "")
    {
        var dlg = new StyledDialogWindow();
        if (owner is not null && owner.IsLoaded && owner.IsVisible)
            dlg.Owner = owner;
        else
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.Configure(message, title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.OK);
        dlg.InputBox.Visibility = Visibility.Visible;
        dlg.InputBox.Text = initialValue;
        dlg.Loaded += (_, _) => { dlg.InputBox.Focus(); dlg.InputBox.SelectAll(); };
        dlg.ShowDialog();
        return dlg.Result == MessageBoxResult.OK ? dlg.InputText : null;
    }

    public void Configure(string message, string title, MessageBoxButton buttons, MessageBoxImage icon, MessageBoxResult defaultResult)
    {
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        var (glyph, bg) = icon switch
        {
            MessageBoxImage.Warning => ("!", WpfColor.FromRgb(0xD9, 0x77, 0x06)),
            MessageBoxImage.Error => ("✕", WpfColor.FromRgb(0xDC, 0x26, 0x26)),
            MessageBoxImage.Question => ("?", WpfColor.FromRgb(0x25, 0x63, 0xEB)),
            _ => ("i", WpfColor.FromRgb(0x25, 0x63, 0xEB)),
        };
        IconGlyph.Text = glyph;
        IconBadge.Background = new SolidColorBrush(bg);

        ButtonsPanel.Children.Clear();
        void AddBtn(string text, MessageBoxResult res, bool primary, bool isCancel = false)
        {
            var btn = new WpfButton
            {
                Content = text,
                Style = (Style)FindResource(primary ? "PrimaryButton" : "CommonButton"),
                MinWidth = 76,
                IsDefault = defaultResult == res || (defaultResult == MessageBoxResult.None && primary),
                IsCancel = isCancel,
                Margin = new Thickness(8, 0, 0, 0),
            };
            btn.Click += (_, _) => { Result = res; DialogResult = true; Close(); };
            ButtonsPanel.Children.Add(btn);
        }

        switch (buttons)
        {
            case MessageBoxButton.YesNo:
                AddBtn("否", MessageBoxResult.No, defaultResult == MessageBoxResult.No, isCancel: true);
                AddBtn("是", MessageBoxResult.Yes, defaultResult != MessageBoxResult.No);
                break;
            case MessageBoxButton.OKCancel:
                AddBtn("取消", MessageBoxResult.Cancel, false, isCancel: true);
                AddBtn("确定", MessageBoxResult.OK, true);
                break;
            default:
                AddBtn("确定", MessageBoxResult.OK, true, isCancel: true);
                break;
        }
    }

    private void Header_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Close_OnClick(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.Cancel;
        Close();
    }
}
