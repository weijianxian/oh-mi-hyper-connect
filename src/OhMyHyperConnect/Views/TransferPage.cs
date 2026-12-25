using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class TransferPage
{
    internal ScrollViewer View { get; }
    internal Button SignInButton { get; }
    internal HyperlinkButton ShowHistoryButton { get; } = new() { Content = "查看全部" };

    internal TransferPage(MainViewModel model, TransferHistory history, RoutedEventHandler signIn,
        RoutedEventHandler chooseFiles, Action<DeviceViewModel, DragEventArgs> drop)
    {
        SignInButton = AccountView.SignIn(signIn);
        var devices = ItemList.Cards(8, model, nameof(model.DeviceCards), () => model.DeviceCards,
            device => FileDropTarget.Create(DeviceRow(device, chooseFiles), () => device, drop));
        var targets = new Grid
        {
            Children =
            {
                AccountView.SigningIn(model),
                AccountView.ConnectionPrompt(SignInButton).VisibleWhen(model, nameof(model.IsSignedOut)),
                Stack(12, DevicePicker.Status(model), devices).VisibleWhen(model, nameof(model.IsSignedIn))
            }
        };
        View = Page(Stack(24, targets, history.Recent(ShowHistoryButton)));
    }

    private static Expander DeviceRow(DeviceViewModel device, RoutedEventHandler chooseFiles)
    {
        var name = new TextBlock
        {
            Style = Style("BodyStrongTextBlockStyle"),
            TextTrimming = TextTrimming.CharacterEllipsis
        }.Centered().Bind(TextBlock.TextProperty, device, nameof(device.DeviceName))
            .Bind(ToolTipService.ToolTipProperty, device, nameof(device.DeviceName));
        var summary = Detail().Bind(TextBlock.TextProperty, device.Sender, nameof(device.Sender.FileSummary))
            .VisibleWhen(device.Sender, nameof(device.Sender.HasFiles));
        var header = Columns(16, [Auto, Star],
            Glyph("\uE772", 20).Centered(), Stack(2, name, summary).Centered());
        header.MinHeight = 44;
        return new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Header = header,
            Content = FileSelection(device, chooseFiles)
        }.Bind(AutomationProperties.NameProperty, device, nameof(device.DeviceName));
    }

    private static StackPanel FileSelection(DeviceViewModel device, RoutedEventHandler chooseFiles)
    {
        var sender = device.Sender;
        var files = ItemList.Files(sender.Files, "待发送文件", 228)
            .VisibleWhen(sender, nameof(sender.HasFiles))
            .Bind(Control.IsEnabledProperty, sender, nameof(sender.CanEditFiles));
        var choose = new Button
        {
            Tag = device,
            Content = Inline(8, Glyph("\uE710", 14), new TextBlock { Text = "添加文件" })
        }.OnClick(chooseFiles).Bind(Control.IsEnabledProperty, sender, nameof(sender.CanEditFiles));
        var send = new Button
        {
            Content = Inline(8, Glyph("\uE724", 16), new TextBlock { Text = "发送" }),
            Style = Style("AccentButtonStyle"),
            Command = sender.SendCommand,
            MinWidth = 88
        }.Bind(AutomationProperties.HelpTextProperty, device, nameof(device.DeviceName));
        return Stack(12,
            files,
            new ProgressBar().Named("正在读取文件信息")
                .Bind(ProgressBar.IsIndeterminateProperty, sender, nameof(sender.IsReadingFiles))
                .VisibleWhen(sender, nameof(sender.IsReadingFiles)),
            Columns(12, [Star, Auto], choose, send));
    }
}
