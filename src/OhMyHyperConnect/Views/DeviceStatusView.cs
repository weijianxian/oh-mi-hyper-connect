using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class DeviceStatusView
{
    private readonly TextBlock _type = Value();
    private readonly TextBlock _model = Value();
    private readonly TextBlock _screen = Value().Live();
    private readonly TextBlock _method = Value();
    private readonly TextBlock _address = Value();
    private readonly TextBlock _message = Detail("正在读取设备信息…").Live();
    private readonly StackPanel _rows;
    private readonly ScrollViewer _content;

    internal static Button Create(MainViewModel owner)
    {
        const string title = "设备信息";
        var flyout = new Flyout();
        var button = new Button
        {
            Style = Style("SubtleButtonStyle"),
            Content = Glyph("\uE946", 16),
            Flyout = flyout
        }.Named(title).Tip(title).VisibleWhen(owner, nameof(owner.IsDeviceConnected));

        DeviceViewModel? device = null;
        DeviceStatusView? view = null;
        CancellationTokenSource? stop = null;
        flyout.Opening += (_, _) =>
        {
            Clear();
            if (owner.CurrentDevice is not { } current || !current.IsCurrentDevice(owner)) return;
            device = current;
            view = new DeviceStatusView(current, button.XamlRoot);
            flyout.Content = view._content;
            device.DeviceStatusDismissed += Dismiss;
            owner.PropertyChanged += CheckDevice;
        };
        flyout.Opened += async (_, _) =>
        {
            if (device == null || view == null || !device.IsCurrentDevice(owner))
            {
                Dismiss();
                return;
            }
            stop = new CancellationTokenSource();
            await device.WatchDeviceStatusAsync(owner, view.Show, stop.Token);
        };
        flyout.Closing += (_, _) => Clear();
        flyout.Closed += (_, _) =>
        {
            Clear();
            flyout.Content = null;
        };
        button.Unloaded += (_, _) => Dismiss();
        return button;

        void CheckDevice(object? sender, PropertyChangedEventArgs args)
        {
            if (device?.IsCurrentDevice(owner) != true) Dismiss();
        }

        void Dismiss()
        {
            Clear();
            flyout.Hide();
        }

        void Clear()
        {
            owner.PropertyChanged -= CheckDevice;
            if (device != null) device.DeviceStatusDismissed -= Dismiss;
            device = null;
            stop?.Cancel();
            stop?.Dispose();
            stop = null;
            view?.Show(null, "");
            view = null;
        }
    }

    private DeviceStatusView(DeviceViewModel device, XamlRoot root)
    {
        var name = Heading("").Bind(TextBlock.TextProperty, device, nameof(device.DeviceName))
            .Bind(ToolTipService.ToolTipProperty, device, nameof(device.DeviceName));
        name.MaxLines = 2;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        _address.FlowDirection = FlowDirection.LeftToRight;
        _rows = Stack(10, Row("设备类型", _type), Row("设备型号", _model), Row("屏幕状态", _screen),
            Row("连接方式", _method), Row("局域网 IP", _address));
        _rows.Visibility = Visibility.Collapsed;
        _content = Page(Stack(12, name, new Grid { Children = { _message, _rows } }));
        _content.Padding = new Thickness(0);
        _content.Width = Math.Clamp(root.Size.Width - 80, 180, 264);
        _content.MaxHeight = Math.Clamp(root.Size.Height - 120, 110, 360);
    }

    private static TextBlock Value() => new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right };

    private static Grid Row(string title, TextBlock value) =>
        Columns(16, [Auto, Star], Detail(title).Centered(), value);

    private void Show(DeviceStatus? status, string message)
    {
        _type.Text = status?.DeviceType ?? "未知";
        _model.Text = status?.Model ?? "未知";
        _screen.Text = status?.IsScreenOn switch { true => "亮屏", false => "息屏", null => "未知" };
        _method.Text = status?.ConnectionMethod ?? "";
        _address.Text = status?.LanAddress ?? "";
        _message.Text = message;
        _message.Visibility = status == null ? Visibility.Visible : Visibility.Collapsed;
        _rows.Visibility = status == null ? Visibility.Collapsed : Visibility.Visible;
    }
}
