using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Shapes;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class DevicePicker
{
    internal static Grid Title(MainViewModel model, Action selectionChanged)
    {
        var name = Heading("", AutomationHeadingLevel.Level1)
            .Bind(TextBlock.TextProperty, model, nameof(model.DeviceTitle));
        name.TextWrapping = TextWrapping.NoWrap;
        name.MaxLines = 1;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var picker = new Button
        {
            AccessKey = "D",
            Flyout = menu,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(-8, 0, 0, 0),
            Padding = new Thickness(7, 2, 7, 2),
            Style = Style("SubtleButtonStyle"),
            Content = Columns(12, [Star, Auto], name, Glyph("\uE70D", 16).Centered())
        }.Bind(AutomationProperties.NameProperty, model, nameof(model.DeviceTitle))
            .Bind(ToolTipService.ToolTipProperty, model, nameof(model.DeviceTitle))
            .VisibleWhen(model, nameof(model.HasDeviceTitle));
        AutomationProperties.SetHelpText(picker, "切换设备 (Alt+D)");
        menu.Opening += (_, _) => Populate(menu, model, picker.XamlRoot, selectionChanged);
        menu.Closed += (_, _) => menu.Items.Clear();
        picker.Unloaded += (_, _) => menu.Hide();
        return new Grid
        {
            Children =
            {
                picker,
                Heading("我的设备", AutomationHeadingLevel.Level1)
                    .VisibleWhen(model, nameof(model.HasNoDeviceTitle))
            }
        };
    }

    // 切换设备和选择接收方使用同一份同名编号。即使只列出部分设备也沿用完整目录中的顺序。
    internal static Dictionary<string, string> DuplicateNames(MainViewModel model) =>
        model.DeviceChoices.GroupBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select((item, index) => (item.StableId, Label: $"{index + 1} · {item.Name}")))
            .ToDictionary(item => item.StableId, item => item.Label, StringComparer.Ordinal);

    private static void Populate(MenuFlyout menu, MainViewModel model, XamlRoot root, Action selectionChanged)
    {
        menu.Items.Clear();
        var online = model.DeviceCards.Select(card => card.Device.StableId).ToHashSet(StringComparer.Ordinal);
        var maxWidth = Math.Clamp(root.Size.Width - 48, 180, 440);
        var names = DuplicateNames(model);
        foreach (var device in model.DeviceChoices)
        {
            var name = names.GetValueOrDefault(device.StableId, device.Name);
            var connected = online.Contains(device.StableId);
            var status = model.IsLanPaused ? "已暂停" : connected ? "已连接" : model.IsDiscovering ? "查找中" : "离线";
            var description = $"{name}，{status}";
            if (device.PreferredRecipient) description += "，常用发送设备";
            var option = new RadioMenuFlyoutItem
            {
                Text = connected ? name : $"{status} · {name}",
                Icon = device.PreferredRecipient ? Glyph("\uE735", 14) : null,
                MaxWidth = maxWidth,
                IsChecked = device.StableId == model.CurrentDeviceId
            }.Named(description).Tip(description);
            option.Click += (_, _) =>
            {
                if (model.IsChangingAccount || model.CurrentDeviceId == device.StableId) return;
                model.SelectDevice(device.StableId);
                if (model.CurrentDeviceId == device.StableId) selectionChanged();
            };
            menu.Items.Add(option);
        }
    }

    internal static Button Refresh(MainViewModel model) =>
        new Button { Content = Glyph("\uE72C", 16), Command = model.RefreshCommand }
            .Tip("刷新设备").Named("刷新设备");

    internal static Grid ConnectionStatus(MainViewModel model)
    {
        var progress = new ProgressRing { Width = 16, Height = 16 }
            .Bind(ProgressRing.IsActiveProperty, model, nameof(model.IsDeviceConnecting));
        AutomationProperties.SetAccessibilityView(progress, AccessibilityView.Raw);
        var indicator = new Grid
        {
            Width = 16,
            Height = 16,
            Children =
            {
                new Ellipse { Width = 8, Height = 8 }
                    .Themed(static dot => dot.Fill = Brush("SystemFillColorSuccessBrush"))
                    .VisibleWhen(model, nameof(model.IsDeviceConnected)),
                new Ellipse { Width = 8, Height = 8 }
                    .Themed(static dot => dot.Fill = Brush("SystemFillColorNeutralBrush"))
                    .VisibleWhen(model, nameof(model.IsDeviceOffline)),
                progress
            }
        };
        var label = Detail().Live().Bind(TextBlock.TextProperty, model, nameof(model.DeviceConnectionStatus))
            .Bind(AutomationProperties.NameProperty, model, nameof(model.DeviceConnectionStatus));
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        var fullText = new ToolTip
        {
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 300 }
                .Bind(TextBlock.TextProperty, model, nameof(model.DeviceConnectionStatus))
        };
        label.IsTextTrimmedChanged += (text, _) => ToolTipService.SetToolTip(text, text.IsTextTrimmed ? fullText : null);
        var battery = ItemList.Cards<DevicePower>(0, model, nameof(model.CurrentDevicePower),
            () => model.CurrentDevicePower is { } power ? [power] : [], PowerIndicator);
        var status = Columns(8, [Auto, Star, Auto], indicator.Centered(), label.Centered(), battery.Centered());
        status.HorizontalAlignment = HorizontalAlignment.Left;
        var actions = new Grid { Children = { DeviceStatusView.Create(model), ForgetButton(model) } };
        var row = Columns(8, [Star, Auto], status, actions);
        row.MinHeight = 32;
        return row;
    }

    private static Button ForgetButton(MainViewModel model)
    {
        var flyout = new Flyout();
        var button = new Button
        {
            Content = "忘记设备",
            Style = Style("SubtleButtonStyle"),
            Flyout = flyout
        }.VisibleWhen(model, nameof(model.IsDeviceOffline));
        flyout.Opening += (_, _) =>
        {
            if (model.OfflineDevice is not { } device) return;
            var cancel = new Button { Content = "取消" }.OnClick((_, _) => flyout.Hide());
            var forget = new Button { Content = "忘记设备" }.OnClick((_, _) =>
            {
                flyout.Hide();
                model.ForgetOfflineDevice(device);
            });
            var panel = Stack(12, Heading($"忘记“{device.Name}”？"),
                Detail("将清除这台设备的常用发送、同步、查找和投屏设置。已接收的文件和传输记录会保留。"),
                Inline(8, cancel, forget));
            panel.MaxWidth = 288;
            flyout.Content = panel;
        };
        flyout.Closed += (_, _) => flyout.Content = null;
        button.Unloaded += (_, _) => flyout.Hide();
        return button;
    }

    private static FrameworkElement PowerIndicator(DevicePower power)
    {
        // Segoe Fluent Icons 的满电及最后两档充电图标与前面的码位不连续。
        const string battery = "\uE850\uE851\uE852\uE853\uE854\uE855\uE856\uE857\uE858\uE859\uE83F";
        const string charging = "\uE85A\uE85B\uE85C\uE85D\uE85E\uE85F\uE860\uE861\uE862\uE83E\uEA93";
        var glyph = (power.IsCharging ? charging : battery)[power.Percentage / 10];
        var icon = Glyph(glyph.ToString(), 16).Centered()
            .Themed(static item => item.Foreground = Brush("TextFillColorSecondaryBrush"));
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var percent = $"{power.Percentage}%";
        var description = power.IsCharging ? $"手机电量 {percent}，正在充电" : $"手机电量 {percent}";
        return Inline(5, icon, Detail(percent).Centered().Named(description)).Tip(description);
    }

    internal static Grid Status(MainViewModel model) => new()
    {
        Children =
        {
            Inline(8,
                new ProgressRing { Width = 16, Height = 16 }
                    .Bind(ProgressRing.IsActiveProperty, model, nameof(model.ShowDiscoveryProgress)),
                Detail("正在查找同账号设备…")).VisibleWhen(model, nameof(model.ShowDiscoveryProgress)),
            Detail().Live()
                .Bind(TextBlock.TextProperty, model, nameof(model.DiscoveryHint))
                .VisibleWhen(model, nameof(model.ShowDiscoveryHint))
        }
    };
}
