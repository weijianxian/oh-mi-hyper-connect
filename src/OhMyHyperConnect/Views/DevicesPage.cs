using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class DevicesPage
{
    internal Grid Title { get; }
    internal ScrollViewer View { get; }
    internal Button SignInButton { get; }
    internal Button RefreshButton { get; }

    internal DevicesPage(MainViewModel model, RoutedEventHandler signIn, Action<TransferDevice> send)
    {
        Title = DevicePicker.Title(model);
        Title.Visibility = Visibility.Collapsed;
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
        var current = ItemList.Cards<DeviceViewModel>(0, model, nameof(model.CurrentDevice),
            () => model.CurrentDevice is { } device ? [device] : [],
            card => DeviceCard.Create(card, send));
        var cached = DeviceCard.Create(null, send).VisibleWhen(model, nameof(model.ShowCachedDevice));
        var selected = Stack(12, DevicePicker.ConnectionStatus(model), new Grid { Children = { cached, current } });
        View = Page(new Grid
        {
            Children =
            {
                AccountView.SigningIn(model),
                login.VisibleWhen(model, nameof(model.IsSignedOut)),
                new Grid
                {
                    Children =
                    {
                        DevicePicker.Status(model).VisibleWhen(model, nameof(model.HasNoDeviceTitle)),
                        selected.VisibleWhen(model, nameof(model.HasDeviceTitle))
                    }
                }.VisibleWhen(model, nameof(model.IsSignedIn))
            }
        });
        View.Visibility = Visibility.Collapsed;
    }
}
