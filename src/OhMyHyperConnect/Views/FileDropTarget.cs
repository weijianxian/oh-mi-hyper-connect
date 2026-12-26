using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class FileDropTarget
{
    internal static Grid Create(FrameworkElement content, Func<DeviceViewModel?> current,
        Action<DeviceViewModel, DragEventArgs> drop, FileSendViewModel? rowSender = null)
    {
        var status = new StackPanel();
        if (rowSender != null) status.Children.Add(ReadingStatus(rowSender));
        var outline = new Border
        {
            IsHitTestVisible = false,
            Opacity = 0,
            BorderThickness = new Thickness(2),
            CornerRadius = (CornerRadius)Application.Current.Resources["OverlayCornerRadius"]
        }.Themed(static border => border.BorderBrush = Brush("AccentFillColorDefaultBrush"));
        var area = new Grid
        {
            Background = new SolidColorBrush(Colors.Transparent),
            AllowDrop = true,
            Children = { content, outline }
        };
        bool? hasFiles = null;
        DeviceViewModel? highlighted = null;
        area.DragOver += (_, args) =>
        {
            // 每次拖动只读一次数据格式。悬停期间只在目标变化时更新界面。
            hasFiles ??= args.DataView.Contains(StandardDataFormats.StorageItems);
            var device = hasFiles.Value ? current() : null;
            if (device is not { Sender.CanEditFiles: true }) device = null;
            args.Handled = true;
            args.AcceptedOperation = device == null ? DataPackageOperation.None : DataPackageOperation.Copy;
            if (device == highlighted) return;

            highlighted = device;
            outline.Opacity = device == null ? 0 : 1;
            if (device != null && args.DragUIOverride is { } preview)
                preview.Caption = $"发送到 {device.DeviceName}（文件夹先预览）";
        };
        area.DragLeave += (_, _) => Clear();
        area.Unloaded += (_, _) => Clear();
        area.Drop += (_, args) =>
        {
            var device = highlighted;
            Clear();
            args.Handled = true;
            if (device is { Sender.CanEditFiles: true } && current() == device)
            {
                args.AcceptedOperation = DataPackageOperation.Copy;
                drop(device, args);
                if (rowSender == null && device.Sender.IsReadingFiles) TrackDrop(status, device);
            }
            else
                args.AcceptedOperation = DataPackageOperation.None;
        };
        return Rows([Auto, Star], status, area);

        void Clear()
        {
            hasFiles = null;
            highlighted = null;
            outline.Opacity = 0;
        }
    }

    // 设备页共用一个拖放区域，读取时的取消按钮只控制放下文件时的设备。
    private static void TrackDrop(StackPanel status, DeviceViewModel device)
    {
        var sender = device.Sender;
        var panel = Stack(2, Detail($"正在读取发往 {device.DeviceName} 的文件…"), ReadingStatus(sender));
        status.Children.Add(panel);
        sender.PropertyChanged += Changed;
        panel.Unloaded += (_, _) => sender.PropertyChanged -= Changed;

        void Changed(object? source, PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(sender.IsReadingFiles) || sender.IsReadingFiles) return;
            panel.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (sender.IsReadingFiles) return;
                sender.PropertyChanged -= Changed;
                status.Children.Remove(panel);
            });
        }
    }

    private static Grid ReadingStatus(FileSendViewModel sender)
    {
        var progress = new ProgressBar().Named("正在读取文件信息")
            .Bind(ProgressBar.IsIndeterminateProperty, sender, nameof(sender.IsReadingFiles));
        var cancel = new Button { Content = "取消读取", Command = sender.CancelReadingCommand };
        var panel = Columns(12, [Star, Auto], progress.Centered(), cancel);
        panel.Margin = new Thickness(0, 0, 0, 8);
        return panel.VisibleWhen(sender, nameof(sender.IsReadingFiles));
    }
}
