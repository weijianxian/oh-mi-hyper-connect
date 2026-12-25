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
    internal static Grid Title(MainViewModel model)
    {
        var name = Heading("", AutomationHeadingLevel.Level1)
            .Bind(TextBlock.TextProperty, model, nameof(model.DeviceTitle));
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var picker = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(-8, 0, 0, 0),
            Padding = new Thickness(7, 2, 7, 2),
            Style = Style("SubtleButtonStyle"),
            Content = Columns(12, [Star, Auto], name, Glyph("\uE70D", 16).Centered())
        }.Bind(AutomationProperties.NameProperty, model, nameof(model.DeviceTitle))
            .Bind(ToolTipService.ToolTipProperty, model, nameof(model.DeviceTitle))
            .VisibleWhen(model, nameof(model.HasDeviceTitle));
        AutomationProperties.SetHelpText(picker, "切换设备");
        picker.Click += (_, _) => ShowDevices(model, picker);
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

    private static void ShowDevices(MainViewModel model, Button picker)
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        foreach (var device in model.DeviceChoices)
        {
            var online = model.DeviceCards.Any(card => card.Device.StableId == device.StableId);
            var option = new RadioMenuFlyoutItem
            {
                Text = online || model.IsDiscovering ? device.Name : $"{device.Name}（离线）",
                IsChecked = device.StableId == model.CurrentDeviceId
            }.Tip(device.Name);
            option.Click += (_, _) => model.SelectDevice(device.StableId);
            menu.Items.Add(option);
        }
        menu.ShowAt(picker);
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
        var label = Detail().Live().Bind(TextBlock.TextProperty, model, nameof(model.DeviceConnectionStatus));
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        var fullText = new ToolTip().Bind(ContentControl.ContentProperty, model, nameof(model.DeviceConnectionStatus));
        label.IsTextTrimmedChanged += (text, _) => ToolTipService.SetToolTip(text, text.IsTextTrimmed ? fullText : null);
        var battery = ItemList.Cards<DevicePower>(0, model, nameof(model.CurrentDevicePower),
            () => model.CurrentDevicePower is { } power ? [power] : [], PowerIndicator);
        var row = Columns(8, [Auto, Star, Auto], indicator.Centered(), label.Centered(),
            Inline(4, battery.Centered(), DeviceStatusView.Create(model)));
        row.HorizontalAlignment = HorizontalAlignment.Left;
        return row;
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
