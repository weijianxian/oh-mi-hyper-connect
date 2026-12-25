using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class AccountView
{
    internal static PersonPicture Avatar(MainViewModel model, double size) =>
        new PersonPicture { Width = size, Height = size }
            .Bind(PersonPicture.DisplayNameProperty, model, nameof(model.AccountNickname))
            .Bind(PersonPicture.ProfilePictureProperty, model, nameof(model.AccountAvatar));

    internal static StackPanel Identity(MainViewModel model) =>
        Stack(2,
            new TextBlock
            {
                Style = Style("BodyStrongTextBlockStyle"),
                TextTrimming = TextTrimming.CharacterEllipsis
            }
                .Bind(TextBlock.TextProperty, model, nameof(model.AccountDisplayName))
                .Bind(ToolTipService.ToolTipProperty, model, nameof(model.AccountDisplayName)),
            Detail().Bind(TextBlock.TextProperty, model, nameof(model.AccountStatus))
                .VisibleWhen(model, nameof(model.ShowAccountStatus))).Centered();

    internal static Border ConnectionPrompt(Button signIn) =>
        Card(Columns(16, [Auto, Star, Auto],
            Glyph("\uE77B", 22),
            new TextBlock
            {
                Text = "登录小米账号，连接同一局域网内的设备。",
                TextWrapping = TextWrapping.Wrap
            }.Centered(),
            signIn));

    internal static Button SignIn(RoutedEventHandler click) =>
        new Button { Content = "扫码登录", Style = Style("AccentButtonStyle") }.OnClick(click);

    internal static StackPanel SigningIn(MainViewModel model) =>
        Inline(12,
            new ProgressRing { Width = 20, Height = 20 }
                .Bind(ProgressRing.IsActiveProperty, model, nameof(model.IsChangingAccount)),
            new TextBlock().Bind(TextBlock.TextProperty, model, nameof(model.AccountStatus)).Live())
            .VisibleWhen(model, nameof(model.IsChangingAccount));
}
