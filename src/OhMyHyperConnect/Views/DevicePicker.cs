using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Shapes;
using OhMyHyperConnect.Core.Transfers;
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
        return Columns(8, [Auto, Star], indicator.Centered(), label.Centered());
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

    internal static ComboBox Create(MainViewModel model)
    {
        var picker = new ComboBox
        {
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "选择同账号设备"
        }.Named("发送到同账号设备")
            .Bind(Control.IsEnabledProperty, model, nameof(model.HasDevices));

        picker.Loaded += (_, _) =>
        {
            model.PropertyChanged += Changed;
            Update(rebuild: true);
        };
        picker.Unloaded += (_, _) => model.PropertyChanged -= Changed;
        picker.SelectionChanged += Selected;
        return picker;

        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(model.Devices)) Update(rebuild: true);
            if (args.PropertyName == nameof(model.SelectedDevice)) Update(rebuild: false);
        }

        void Selected(object sender, SelectionChangedEventArgs args)
        {
            if (picker.SelectedItem is ComboBoxItem { Tag: TransferDevice device })
                model.SelectedDevice = device;
        }

        void Update(bool rebuild)
        {
            // 替换列表时 WinUI 会暂时取消选择，按设备身份恢复，避免把临时状态写回模型。
            picker.SelectionChanged -= Selected;
            try
            {
                if (rebuild) picker.ItemsSource = model.Devices.Select(Option).ToArray();
                picker.SelectedItem = picker.Items.Cast<ComboBoxItem>().FirstOrDefault(
                    item => ((TransferDevice)item.Tag).Id == model.SelectedDevice?.Id);
            }
            finally
            {
                picker.SelectionChanged += Selected;
            }
        }
    }

    private static ComboBoxItem Option(TransferDevice device) => new()
    {
        Tag = device,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Content = Columns(10, [Star, Auto],
            new TextBlock { Text = device.Name, TextTrimming = TextTrimming.CharacterEllipsis }.Tip(device.Name),
            Detail("在线").Centered())
    };
}
