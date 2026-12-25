using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class SettingsPage
{
    internal ScrollViewer View { get; }
    internal Button SignInButton { get; }
    internal Button SignOutButton { get; }

    internal SettingsPage(MainViewModel model, RoutedEventHandler account, RoutedEventHandler openFolder)
    {
        SignInButton = AccountView.SignIn(account).VisibleWhen(model, nameof(model.IsSignedOut));
        SignOutButton = new Button { Content = "退出登录" }.OnClick(account)
            .VisibleWhen(model, nameof(model.IsSignedIn));
        var identity = Card(Columns(16, [Auto, Star, Auto],
            AccountView.Avatar(model, 40),
            AccountView.Identity(model),
            new Grid { Children = { SignInButton, SignOutButton } }.Centered()));
        var computer = Card(Columns(16, [Auto, Star],
            Glyph("\uE7F4", 22),
            Setting("本机名称", Environment.MachineName)));
        var folder = Card(Columns(16, [Auto, Star, Auto],
            Glyph("\uE8B7", 22),
            Setting("接收位置", model.Destination).Tip(model.Destination),
            new Button { Content = "打开文件夹" }.OnClick(openFolder)));
        var about = Card(Columns(16, [Auto, Star],
            new Image
            {
                Source = new BitmapImage(new Uri("ms-appx:///Assets/AppIcon.png")),
                Width = 44,
                Height = 44
            },
            Setting("Oh My Hyper Connect", $"版本 {typeof(App).Assembly.GetName().Version?.ToString(3)}")));

        View = Page(Stack(24,
            Stack(8, Heading("账号和设备"), Stack(4, identity, computer)),
            Stack(8, Heading("文件互传"), folder),
            Stack(8, Heading("关于"), about)));
    }

    private static StackPanel Setting(string name, string value)
    {
        var detail = Detail(value);
        detail.IsTextSelectionEnabled = true;
        return Stack(3, new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap }, detail).Centered();
    }
}
