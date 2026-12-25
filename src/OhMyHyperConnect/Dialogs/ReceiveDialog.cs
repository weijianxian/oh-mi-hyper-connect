using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Dialogs;

public sealed partial class ReceiveDialog : ContentDialog
{
    public ReceiveDialog(TransferSnapshot offer, string destination)
    {
        var files = offer.Files.Select(file => new FileItem(file)).ToArray();
        Style = Ui.Style("DefaultContentDialogStyle");
        Title = "接收文件？";
        PrimaryButtonText = "接收";
        CloseButtonText = "拒绝";
        DefaultButton = ContentDialogButton.Close;
        Content = Stack(12,
            Stack(4,
                Heading($"来自 {offer.Device.Name}"),
                new TextBlock { Text = FileItem.Summary(files) }
                    .Themed(static text => text.Foreground = Brush("TextFillColorSecondaryBrush"))),
            ItemList.Files(files, "对方发送的文件", 220),
            Stack(4,
                Heading("保存到"),
                new TextBlock { Text = destination, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }));
    }
}
