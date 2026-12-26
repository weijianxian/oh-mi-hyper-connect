using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class SettingsPage
{
    internal ScrollViewer View { get; }
    internal Button SignInButton { get; }
    internal Button SignOutButton { get; }
    internal Button ChangeLanState { get; }
    internal ToggleSwitch CloseToTray { get; } = new() { MinWidth = 0, OnContent = "", OffContent = "" };
    internal ToggleSwitch StartAtLogin { get; } = ShortcutToggle();
    internal ToggleSwitch SendTo { get; } = ShortcutToggle();
    internal ToggleSwitch DropPanel { get; } = ShortcutToggle();
    internal StackPanel SystemSettings { get; }

    internal SettingsPage(MainViewModel model, RoutedEventHandler account, RoutedEventHandler openFolder,
        RoutedEventHandler changeFolder, UpdateSetting updates, DeviceNameSetting deviceName, LanAdapterSetting lanAdapter)
    {
        SignInButton = AccountView.SignIn(account).VisibleWhen(model, nameof(model.IsSignedOut));
        SignOutButton = new Button { Content = "退出登录" }.OnClick(account)
            .VisibleWhen(model, nameof(model.IsSignedIn));
        ChangeLanState = new Button().Bind(ContentControl.ContentProperty, model, nameof(model.LanAction))
            .Bind(Control.IsEnabledProperty, model, nameof(model.CanChangeLanState));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(ChangeLanState, "局域网互联");
        var lan = Card(Columns(16, [Auto, Star, Auto],
            Glyph("\uE968", 22),
            Stack(2, Heading("局域网互联"),
                Detail().Bind(TextBlock.TextProperty, model, nameof(model.LanStatus))
                    .VisibleWhen(model, nameof(model.IsLanPaused))).Centered(),
            ChangeLanState.Centered())).VisibleWhen(model, nameof(model.IsSignedIn));
        var identity = Card(Columns(16, [Auto, Star, Auto],
            AccountView.Avatar(model, 40),
            AccountView.Identity(model),
            new Grid { Children = { SignInButton, SignOutButton } }.Centered()));
        var path = Detail()
            .Bind(TextBlock.TextProperty, model, nameof(model.Destination))
            .Bind(ToolTipService.ToolTipProperty, model, nameof(model.Destination));
        path.MaxLines = 2;
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        var folder = Card(Columns(16, [Auto, Star],
            Glyph("\uE8B7", 22),
            Stack(8, Setting("接收位置", path),
                Inline(8,
                    new Button { Content = "更改位置" }.OnClick(changeFolder)
                        .Bind(Control.IsEnabledProperty, model, nameof(model.CanUseReceiveFolder)),
                    new Button { Content = "打开文件夹" }.OnClick(openFolder)
                        .Bind(Control.IsEnabledProperty, model, nameof(model.CanUseReceiveFolder))
                        .Bind(ToolTipService.ToolTipProperty, model, nameof(model.Destination))))));
        var separateFolders = ToggleSetting("\uE8B7", "每批接收文件单独建文件夹",
            ShortcutToggle()
                .Bind(Control.IsEnabledProperty, model, nameof(model.CanChangeSeparateReceiveFolders))
                .Bind(ToggleSwitch.IsOnProperty, model, nameof(model.SeparateReceiveFolders), BindingMode.TwoWay));
        const string autoReceiveLabel = "自动接收同账号设备的文件";
        var autoReceive = Card(Columns(16, [Auto, Star, Auto],
            Glyph("\uE896", 22),
            Stack(3,
                new TextBlock { Text = autoReceiveLabel, TextWrapping = TextWrapping.Wrap },
                Detail("登录小米账号后可开启").VisibleWhen(model, nameof(model.IsSignedOut))).Centered(),
            new ToggleSwitch { MinWidth = 0, OnContent = "", OffContent = "" }.Named(autoReceiveLabel)
                .Bind(Control.IsEnabledProperty, model, nameof(model.CanChangeAutoReceive))
                .Bind(ToggleSwitch.IsOnProperty, model, nameof(model.AutoReceive), BindingMode.TwoWay)));
        var about = Card(Columns(16, [Auto, Star],
            new Image
            {
                Source = new BitmapImage(new Uri("ms-appx:///Assets/AppIcon.png")),
                Width = 44,
                Height = 44
            },
            Setting("Oh My Hyper Connect", Detail($"版本 {typeof(App).Assembly.GetName().Version?.ToString(3)}"))));

        SystemSettings = Stack(4,
            ToggleSetting("\uE950", "关闭主窗口后在托盘运行", CloseToTray),
            ToggleSetting("\uE898", "拖动文件时显示发送浮窗", DropPanel),
            ToggleSetting("\uE768", "登录 Windows 时启动", StartAtLogin),
            ToggleSetting("\uE8B7", "添加到资源管理器的“发送到”菜单", SendTo));
        View = Page(Stack(24,
            Stack(8, Heading("账号和设备"), Stack(4, identity, deviceName.View, lan)),
            Stack(8, Heading("文件互传"), Stack(4, folder, separateFolders, autoReceive, lanAdapter.View)),
            Stack(8, Heading("系统"), SystemSettings),
            Stack(8, Heading("关于"), Stack(4, about, updates.View))));
    }

    private static ToggleSwitch ShortcutToggle() => new()
    {
        MinWidth = 0, OnContent = "", OffContent = "", IsEnabled = false
    };

    private static Border ToggleSetting(string glyph, string title, ToggleSwitch toggle) =>
        Card(Columns(16, [Auto, Star, Auto], Glyph(glyph, 22),
            new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap }.Centered(), toggle.Named(title)));

    private static StackPanel Setting(string name, TextBlock detail)
    {
        detail.IsTextSelectionEnabled = true;
        return Stack(3, new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap }, detail).Centered();
    }
}
