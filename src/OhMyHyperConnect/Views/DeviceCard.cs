using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Devices;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static partial class DeviceCard
{
    internal static Border Create(MainViewModel owner, DeviceViewModel? model, RoutedEventHandler chooseFiles,
        Action? showTestNotification)
    {
        var files = new Button { Tag = model, Content = "发送文件", IsEnabled = model != null };
        var screen = new Button { Content = "开始投屏", IsEnabled = model != null };
        var clipboard = Switch("剪贴板互通", owner, model, nameof(owner.RememberedClipboardEnabled),
            nameof(model.ClipboardEnabled), nameof(model.CanToggleClipboard));
        var notifications = model == null
            ? CachedNotificationSwitch(owner)
            : Switch("通知同步", owner, model, nameof(owner.RememberedNotificationsEnabled),
                nameof(model.NotificationsEnabled), nameof(model.CanToggleNotifications));
        if (model != null)
        {
            files.OnClick(chooseFiles).Bind(Control.IsEnabledProperty, model.Sender, nameof(model.Sender.CanEditFiles));
            screen.Bind(ContentControl.ContentProperty, model, nameof(model.ScreenAction))
                .Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
                .Bind(Control.IsEnabledProperty, model, nameof(model.CanToggleScreen))
                .OnClick((_, _) => ToggleScreen(model));
        }

        var header = Row("\uE8AB", new TextBlock { Text = "文件互传" }, files);
        header.Padding = new Thickness(20, 16, 20, 16);

        var card = Card(Stack(0,
            header,
            Feature("\uE8B7", "手机文件", model, nameof(model.RemoteFileStatus), RemoteFileWindow.CreateButton(owner, model)),
            Feature("\uE7F4", "投屏", model, nameof(model.ScreenStatus), screen),
            Feature("\uE722", "手机相机", model, nameof(model.CameraStatus), CameraWindow.CreateButton(owner, model)),
            Feature("\uE774", "应用接力", model, nameof(model.RelayStatus), AppRelayView.Create(owner, model)),
            Feature("\uE77F", "剪贴板互通", model, nameof(model.ClipboardStatus), clipboard,
                Inline(6, ClipboardTextButton(owner, model), ClipboardSettings(owner, model))),
            Feature("\uEA8F", "通知同步", model, nameof(model.NotificationStatus), notifications,
                Inline(4, NotificationAppPicker.Create(model), NotificationHelp(showTestNotification)))));
        card.Padding = new Thickness(0);
        return card;
    }

    private static Button ClipboardSettings(MainViewModel owner, DeviceViewModel? model)
    {
        var button = new Button { Content = "同步内容", IsEnabled = model != null }.Named("选择剪贴板同步内容");
        if (model == null) return button;

        var images = new CheckBox { Content = "图片（最大 8 MB）" };
        var html = new CheckBox { Content = "富文本" };
        var save = new Button { Content = "保存", Style = Style("AccentButtonStyle") };
        var cancel = new Button { Content = "取消" };
        var flyout = new Flyout
        {
            Content = Stack(8, Detail("除文本外，还可同步"), images, html, Inline(8, save, cancel))
        };
        flyout.Opening += (_, _) =>
        {
            images.IsChecked = model.ClipboardFormats.Images;
            html.IsChecked = model.ClipboardFormats.Html;
        };
        save.Click += (_, _) =>
        {
            if (owner.CurrentDevice == model)
                model.SetClipboardFormats(new ClipboardOptions(images.IsChecked == true, html.IsChecked == true));
            flyout.Hide();
        };
        cancel.Click += (_, _) => flyout.Hide();
        button.Unloaded += (_, _) => flyout.Hide();
        button.Flyout = flyout;
        return button.Bind(Control.IsEnabledProperty, model, nameof(model.CanToggleClipboard));
    }

    private static Button NotificationHelp(Action? showTestNotification)
    {
        const string title = "为什么没收到通知？";
        const string manualSteps = "请手动打开“设置 → 系统 → 通知”。";
        var hint = Detail().Live();
        hint.Visibility = Visibility.Collapsed;
        var settings = new Button { Content = "打开 Windows 通知设置", HorizontalAlignment = HorizontalAlignment.Stretch };
        var test = new Button
        {
            Content = "测试 Windows 通知", HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = showTestNotification == null ? Visibility.Collapsed : Visibility.Visible
        };
        test.Click += async (_, _) =>
        {
            if (showTestNotification == null || !test.IsEnabled) return;
            test.IsEnabled = settings.IsEnabled = false;
            hint.Visibility = Visibility.Visible;
            hint.Text = "正在发送测试通知…";
            try
            {
                await Task.Run(showTestNotification);
                hint.Text = "测试通知已提交给 Windows，请查看通知中心。";
            }
            catch (Exception error) when (error is NotificationUnavailableException or NotificationDisplayException)
            {
                hint.Text = error.Message;
            }
            catch (Exception error)
            {
                hint.Text = $"测试通知失败（0x{error.HResult:X8}）。";
            }
            finally { test.IsEnabled = settings.IsEnabled = true; }
        };
        settings.Click += async (_, _) =>
        {
            test.IsEnabled = settings.IsEnabled = false;
            hint.Visibility = Visibility.Collapsed;
            try
            {
                if (await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:notifications"))) return;
                hint.Text = manualSteps;
            }
            catch (Exception error)
            {
                hint.Text = $"打开设置失败（0x{error.HResult:X8}）。{manualSteps}";
            }
            finally { test.IsEnabled = settings.IsEnabled = true; }
            hint.Visibility = Visibility.Visible;
        };

        var help = Stack(10, Heading(title),
            Detail("手机通常只在首次授权时弹窗。应用一直待确认时，检查是否已安装，再关闭并重新开启通知同步。"),
            Detail("已确认后，请锁屏再收一条新消息。部分系统通过云端转发，当前仅支持局域网接收。"),
            Detail("显示已收到却没有横幅时，请检查 Windows 通知设置和勿扰模式。"),
            test, hint, settings);
        help.MaxWidth = 260;
        var flyout = new Flyout { Content = help };
        flyout.Opening += (_, _) =>
        {
            if (test.IsEnabled) hint.Visibility = Visibility.Collapsed;
        };
        return new Button
        {
            Content = Glyph("\uE946", 16),
            Style = Style("SubtleButtonStyle"),
            Flyout = flyout
        }.Named(title).Tip(title);
    }

    private static ToggleSwitch CreateSwitch(string name, bool enabled) =>
        new ToggleSwitch
        {
            MinWidth = 0, OffContent = "", OnContent = "", IsEnabled = enabled
        }.Named(name);

    private static FrameworkElement CachedNotificationSwitch(MainViewModel owner) =>
        // 缓存卡片由多台设备共用。每个开关只操作创建时的设备，切换设备时不触发写回。
        ItemList.Cards<(string StableId, bool Enabled)>(0, owner, nameof(owner.RememberedNotificationsEnabled),
            () => owner.ShowCachedDevice && owner.CurrentDeviceId is { } id
                ? [(id, owner.RememberedNotificationsEnabled)] : [],
            item =>
            {
                var toggle = CreateSwitch("通知同步", item.Enabled);
                toggle.IsOn = item.Enabled;
                toggle.Toggled += (_, _) =>
                {
                    if (!toggle.IsOn) owner.DisableCachedNotifications(item.StableId);
                };
                return toggle;
            });

    private static ToggleSwitch Switch(string name, MainViewModel owner, DeviceViewModel? model,
        string remembered, string enabled, string canToggle)
    {
        var toggle = CreateSwitch(name, model != null);
        if (model == null) return toggle.Bind(ToggleSwitch.IsOnProperty, owner, remembered);
        return toggle.Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
            .Bind(Control.IsEnabledProperty, model, canToggle)
            .Bind(ToggleSwitch.IsOnProperty, model, enabled, BindingMode.TwoWay);
    }

    private static void ToggleScreen(DeviceViewModel model)
    {
        if (!model.CanToggleScreen) return;
        if (model.Screen == ScreenPhase.Idle) ScreenWindow.Open(model);
        else model.StopScreen();
    }

    private static Grid Row(string glyph, FrameworkElement label, FrameworkElement action) =>
        Columns(16, [new GridLength(28), Star, Auto],
            Glyph(glyph, 20), label.Centered(), action.Centered());

    private static Border Feature(string glyph, string title, DeviceViewModel? model, string status, FrameworkElement action,
        FrameworkElement? options = null)
    {
        var label = Stack(2, new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        if (model != null) label.Children.Add(Detail().Live().Bind(TextBlock.TextProperty, model, status));
        if (options != null)
        {
            options.Margin = new Thickness(0, 6, 0, 0);
            label.Children.Add(options);
        }
        return new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(20, 12, 20, 12),
            Child = Row(glyph, label, action)
        }.Themed(static row => row.BorderBrush = Brush("DividerStrokeColorDefaultBrush"));
    }
}
