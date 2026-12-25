using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class DevicesPage
{
    internal Grid Title { get; }
    internal Grid View { get; }
    internal Button SignInButton { get; }

    internal DevicesPage(MainViewModel model, TransferHistory history, RoutedEventHandler signIn,
        RoutedEventHandler chooseFiles, Action<DeviceViewModel, DragEventArgs> drop, Action? showTestNotification)
    {
        Title = DevicePicker.Title(model);
        Title.Visibility = Visibility.Collapsed;
        SignInButton = AccountView.SignIn(signIn);
        var current = ItemList.Cards<DeviceViewModel>(0, model, nameof(model.CurrentDevice),
            () => model.CurrentDevice is { } device ? [device] : [],
            card => DeviceCard.Create(model, card, chooseFiles, showTestNotification));
        var cached = DeviceCard.Create(model, null, chooseFiles, showTestNotification)
            .VisibleWhen(model, nameof(model.ShowCachedDevice));
        var selected = Stack(12, DevicePicker.ConnectionStatus(model), new Grid { Children = { cached, current } });
        var device = new Grid
        {
            Children =
            {
                DevicePicker.Status(model).VisibleWhen(model, nameof(model.HasNoDeviceTitle)),
                selected.VisibleWhen(model, nameof(model.HasDeviceTitle))
            }
        };
        var page = Page(new Grid
        {
            Children =
            {
                AccountView.SigningIn(model),
                AccountView.ConnectionPrompt(SignInButton).VisibleWhen(model, nameof(model.IsSignedOut)),
                Stack(16, device, history.ForCurrentDevice()).VisibleWhen(model, nameof(model.IsSignedIn))
            }
        });
        View = FileDropTarget.Create(page, () => model.CurrentDevice, drop);
        View.Visibility = Visibility.Collapsed;
    }
}
