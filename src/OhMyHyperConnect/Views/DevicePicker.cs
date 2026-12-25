using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class DevicePicker
{
    internal static Button Refresh(MainViewModel model) =>
        new Button { Content = Glyph("\uE72C", 16), Command = model.RefreshCommand }
            .Tip("刷新设备").Named("刷新设备");

    internal static Grid Status(MainViewModel model) => new()
    {
        Children =
        {
            Inline(8,
                new ProgressRing { Width = 16, Height = 16 }
                    .Bind(ProgressRing.IsActiveProperty, model, nameof(model.IsDiscovering)),
                Detail("正在查找同账号设备…")).VisibleWhen(model, nameof(model.IsDiscovering)),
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
