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
    internal static StackPanel Create(MainViewModel owner, DeviceViewModel? model, RoutedEventHandler chooseFiles,
        Action? showTestNotification)
    {
        var screen = new Button { Content = "开始投屏", IsEnabled = model != null };
        var clipboard = Switch("剪贴板互通", owner, model, nameof(owner.RememberedClipboardEnabled),
            nameof(model.ClipboardEnabled), nameof(model.CanToggleClipboard));
        var notifications = model == null
            ? CachedSwitch("通知同步", owner, nameof(owner.RememberedNotificationsEnabled),
                () => owner.RememberedNotificationsEnabled, owner.DisableCachedNotifications)
            : Switch("通知同步", owner, model, nameof(owner.RememberedNotificationsEnabled),
                nameof(model.NotificationsEnabled), nameof(model.CanToggleNotifications));
        const string findComputer = "用手机查找这台电脑";
        var localRing = model == null
            ? CachedSwitch(findComputer, owner, nameof(owner.RememberedLocalRingEnabled),
                () => owner.RememberedLocalRingEnabled, owner.DisableCachedLocalRing)
            : Switch(findComputer, owner, model, nameof(owner.RememberedLocalRingEnabled),
                nameof(model.LocalRingEnabled), nameof(model.CanToggleLocalRing));
        if (model != null)
        {
            screen.Bind(ContentControl.ContentProperty, model, nameof(model.ScreenAction))
                .Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
                .Bind(Control.IsEnabledProperty, model, nameof(model.CanToggleScreen))
                .OnClick((_, _) =>
                {
                    if (model.IsCurrentDevice(owner)) ToggleScreen(owner, model);
                });
        }

        var files = Pair(
            Feature("\uE8AB", "文件互传", model, null, FileButtons(owner, model, chooseFiles)),
            Feature("\uE8B7", "手机文件", model, nameof(model.RemoteFileStatus), RemoteFileWindow.CreateButton(owner, model)));
        var video = Pair(
            Feature("\uE7F4", "投屏", model, nameof(model.ScreenStatus), DescribeAction("投屏", screen)),
            Feature("\uE722", "手机相机", model, nameof(model.CameraStatus),
                DescribeAction("手机相机", CameraWindow.CreateButton(owner, model))));
        var collaboration = Stack(4,
            Feature("\uE774", "应用接力", model, nameof(model.RelayStatus), AppRelayView.Create(owner, model)),
            Feature("\uE77F", "剪贴板互通", model, nameof(model.ClipboardStatus), clipboard,
                Inline(6, ClipboardTextButton(owner, model), ClipboardSettings(owner, model))),
            Feature("\uEA8F", "通知同步", model, nameof(model.NotificationStatus), notifications,
                Inline(4, NotificationAppPicker.Create(model), NotificationHelp(showTestNotification))));
        var find = Stack(4,
            Feature("\uE721", "查找手机", model, nameof(model.RingStatus), RingButtons(owner, model)),
            Feature("\uE7F4", findComputer, model, nameof(model.LocalRingStatus), localRing,
                LocalRingView.StopButton(owner, model)));
        return Stack(20, Stack(4, files, video),
            Stack(8, Heading("跨设备协作"), collaboration),
            Stack(8, Heading("设备查找"), find));
    }

    private static StackPanel FileButtons(MainViewModel owner, DeviceViewModel? model, RoutedEventHandler chooseFiles)
    {
        var files = new Button
        {
            Content = "发送文件", Tag = model, Style = Style("AccentButtonStyle"), IsEnabled = model != null
        }.Named("发送文件").Tip("选择文件发送，也可将文件或文件夹拖到此页");
        var folder = new Button { Content = Glyph("\uE8B7", 16), IsEnabled = model != null }
            .Named("发送文件夹").Tip("选择文件夹，预览后发送");
        if (model != null)
        {
            folder.Tag = new FileSendRequest(model, FileSendAction.Folder);
            foreach (var button in new[] { files, folder })
                button.Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
                    .Bind(Control.IsEnabledProperty, model.Sender, nameof(model.Sender.CanEditFiles))
                    .OnClick((sender, args) =>
                    {
                        if (model.IsCurrentDevice(owner)) chooseFiles(sender, args);
                    });
        }
        return Inline(6, files, folder);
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
            if (model.IsCurrentDevice(owner) && model.CanToggleClipboard)
                model.SetClipboardFormats(new ClipboardOptions(images.IsChecked == true, html.IsChecked == true));
            flyout.Hide();
        };
        cancel.Click += (_, _) => flyout.Hide();
        button.Unloaded += (_, _) => flyout.Hide();
        button.Flyout = flyout;
        return button.Bind(Control.IsEnabledProperty, model, nameof(model.CanToggleClipboard));
    }

    private static StackPanel RingButtons(MainViewModel owner, DeviceViewModel? model)
    {
        var start = new Button { Content = "响铃", IsEnabled = model != null }.Named("让手机响铃");
        var stop = new Button { Content = "停止", IsEnabled = model != null }.Named("停止手机响铃");
        if (model != null)
        {
            start.Bind(Control.IsEnabledProperty, model, nameof(model.CanStartRing))
                .Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
                .OnClick((_, _) =>
                {
                    if (model.IsCurrentDevice(owner)) model.SetRing(true);
                });
            stop.Bind(Control.IsEnabledProperty, model, nameof(model.CanStopRing))
                .Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
                .OnClick((_, _) =>
                {
                    if (model.IsCurrentDevice(owner)) model.SetRing(false);
                });
        }
        return Inline(8, start, stop);
    }

    private static Button NotificationHelp(Action? showTestNotification)
    {
        const string title = "为什么没收到通知？";
        const string manualSteps = "请手动打开“设置 → 系统 → 通知”。";
        var hint = Detail().Live();
        hint.Visibility = Visibility.Collapsed;
        var settings = new Button
        {
            Content = new TextBlock { Text = "打开 Windows 通知设置", TextWrapping = TextWrapping.Wrap },
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var test = new Button
        {
            Content = new TextBlock { Text = "测试 Windows 通知", TextWrapping = TextWrapping.Wrap },
            HorizontalAlignment = HorizontalAlignment.Stretch,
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

        var help = Page(Stack(10, Heading(title),
            Detail("手机通常只在首次授权时弹窗。应用一直待确认时，检查是否已安装，再关闭并重新开启通知同步。"),
            Detail("已确认后，请锁屏再收一条新消息。部分系统通过云端转发，当前仅支持局域网接收。"),
            Detail("显示已收到却没有横幅时，请检查 Windows 通知设置和勿扰模式。"),
            test, hint, settings));
        help.Padding = new Thickness(0, 0, 8, 0);
        var flyout = new Flyout { Content = help };
        var button = new Button
        {
            Content = Glyph("\uE946", 16),
            Style = Style("SubtleButtonStyle"),
            Flyout = flyout
        }.Named(title).Tip(title);
        flyout.Opening += (_, _) =>
        {
            var size = button.XamlRoot.Size;
            help.Width = Math.Clamp(size.Width - 80, 180, 280);
            help.MaxHeight = Math.Clamp(size.Height - 100, 110, 420);
            if (test.IsEnabled) hint.Visibility = Visibility.Collapsed;
        };
        button.Unloaded += (_, _) => flyout.Hide();
        return button;
    }

    private static ToggleSwitch CreateSwitch(string name, bool enabled) =>
        new ToggleSwitch
        {
            MinWidth = 0, OffContent = "", OnContent = "", IsEnabled = enabled
        }.Named(name);

    private static FrameworkElement CachedSwitch(string title, MainViewModel owner, string property,
        Func<bool> read, Action<string> disable) =>
        // 缓存卡片由多台设备共用。每个开关只操作创建时的设备，切换设备时不触发写回。
        ItemList.Cards<(string StableId, bool Enabled)>(0, owner, property,
            () => owner.ShowCachedDevice && owner.CurrentDeviceId is { } id
                ? [(id, read())] : [],
            item =>
            {
                var toggle = CreateSwitch(title, item.Enabled);
                toggle.IsOn = item.Enabled;
                toggle.Toggled += (_, _) =>
                {
                    if (!toggle.IsOn) disable(item.StableId);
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

    private static void ToggleScreen(MainViewModel owner, DeviceViewModel model)
    {
        if (!model.CanToggleScreen) return;
        if (model.Screen != ScreenPhase.Idle)
        {
            model.StopScreen();
            return;
        }
        ScreenWindow.TryOpen(owner, model);
    }
}
