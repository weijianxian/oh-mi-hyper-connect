using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OhMyHyperConnect.ViewModels;
using Windows.System;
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
        var recent = ItemList.Cards<string>(0, model, nameof(model.DeviceTransfers),
            () => model.CurrentDeviceId is { } id && model.DeviceTransfers.Count > 0 ? [id] : [],
            _ => Stack(8, Heading("最近传输"), history.ForCurrentDevice()));
        var page = Page(new Grid
        {
            Children =
            {
                AccountView.SigningIn(model),
                AccountView.ConnectionPrompt(SignInButton).VisibleWhen(model, nameof(model.IsSignedOut)),
                Stack(20, device, recent).VisibleWhen(model, nameof(model.IsSignedIn))
            }
        });
        Title = DevicePicker.Title(model, () => page.ChangeView(null, 0, null, true));
        Title.Visibility = Visibility.Collapsed;
        View = FileDropTarget.Create(page, () => model.CurrentDevice, drop);
        View.Visibility = Visibility.Collapsed;
        Title.KeyDown += Refresh;
        View.KeyDown += Refresh;

        void Refresh(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key != VirtualKey.F5 || model.IsChangingAccount || !model.RefreshCommand.CanExecute(null)) return;
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown) model.RefreshCommand.Execute(null);
        }
    }
}
