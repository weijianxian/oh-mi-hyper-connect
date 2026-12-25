using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class DevicesPage
{
    internal ScrollViewer View { get; }
    internal Button SignInButton { get; }
    internal Button RefreshButton { get; }

    internal DevicesPage(MainViewModel model, RoutedEventHandler signIn, Action<TransferDevice> send)
    {
        SignInButton = AccountView.SignIn(signIn);
        RefreshButton = DevicePicker.Refresh(model).VisibleWhen(model, nameof(model.IsSignedIn));
        var login = Card(Columns(16, [Auto, Star, Auto],
            Glyph("\uE77B", 22),
            new TextBlock
            {
                Text = "登录小米账号，连接同一局域网内的设备。",
                TextWrapping = TextWrapping.Wrap
            }.Centered(),
            SignInButton));
        var cards = ItemList.Cards(16, model, nameof(model.DeviceCards), () => model.DeviceCards,
            card => DeviceCard.Create(card, send));
        View = Page(new Grid
        {
            Children =
            {
                AccountView.SigningIn(model),
                login.VisibleWhen(model, nameof(model.IsSignedOut)),
                Stack(12, DevicePicker.Status(model), cards).VisibleWhen(model, nameof(model.IsSignedIn))
            }
        });
        View.Visibility = Visibility.Collapsed;
    }
}
