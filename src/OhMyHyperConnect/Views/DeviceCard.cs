using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class DeviceCard
{
    internal static Border Create(TransferDevice device, Action<TransferDevice> send)
    {
        var name = Heading(device.Name).Tip(device.Name);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.TextWrapping = TextWrapping.NoWrap;

        return Card(Columns(16, [new GridLength(28), Star, Auto],
            Glyph("\uE772", 20),
            Stack(2, name, Detail("在线")).Centered(),
            new Button { Content = "发送文件" }.OnClick((_, _) => send(device))));
    }
}
