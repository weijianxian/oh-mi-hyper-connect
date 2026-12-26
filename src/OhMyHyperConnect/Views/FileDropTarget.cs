using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class FileDropTarget
{
    internal static Grid Create(FrameworkElement content, Func<DeviceViewModel?> current,
        Action<DeviceViewModel, DragEventArgs> drop, FileSendViewModel? rowSender = null)
    {
        var status = new StackPanel();
        if (rowSender != null) status.Children.Add(ReadingStatus(rowSender));
        var area = CreateArea(content, current, (device, args) =>
        {
            drop(device, args);
            if (rowSender == null && device.Sender.IsReadingFiles) TrackDrop(status, device);
        });
        return Rows([Auto, Star], status, area);
    }

    // 投屏画面只叠加拖放描边，避免读取状态改变视频尺寸和反控坐标。
    internal static Grid CreateArea(FrameworkElement content, Func<DeviceViewModel?> current,
        Action<DeviceViewModel, DragEventArgs> drop)
    {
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
        var busy = false;
        area.DragOver += (_, args) =>
        {
            // 每次拖动只读一次数据格式。悬停期间只在目标变化时更新界面。
            hasFiles ??= args.DataView.Contains(StandardDataFormats.StorageItems);
            var target = hasFiles.Value ? current() : null;
            var device = target is { Sender.CanEditFiles: true } ? target : null;
            var unavailable = target?.Sender.Target != null && device == null;
            args.Handled = true;
            args.AcceptedOperation = device == null ? DataPackageOperation.None : DataPackageOperation.Copy;
            if (device == highlighted && unavailable == busy) return;

            highlighted = device;
            busy = unavailable;
            outline.Opacity = device == null ? 0 : 1;
            if (args.DragUIOverride is { } preview)
                preview.Caption = device != null ? $"发送到 {device.DeviceName}（文件夹先预览）" :
                    busy ? "设备正在处理其他文件" : "";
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
            }
            else
                args.AcceptedOperation = DataPackageOperation.None;
        };
        return area;

        void Clear()
        {
            hasFiles = null;
            highlighted = null;
            busy = false;
            outline.Opacity = 0;
        }
    }

    internal static async Task<string[]> ReadPathsAsync(DragEventArgs args, CancellationToken token)
    {
        // 取完路径即释放资源管理器的拖放会话，目录展开、确认和传输在此之后进行。
        var deferral = args.GetDeferral();
        try
        {
            var paths = await StoragePathsAsync(args.DataView, token);
            if (paths.Length == 0) throw new FileSelectionException("没有读到拖入的文件，请使用文件选择器重试。");
            return paths;
        }
        finally
        {
            deferral.Complete();
        }
    }

    internal static async Task<string[]> StoragePathsAsync(DataPackageView data, CancellationToken token)
    {
        if (!data.Contains(StandardDataFormats.StorageItems)) return [];
        var items = await data.GetStorageItemsAsync().AsTask(token);
        if (items.Count > FileSelection.MaxEntries) throw FileSelection.TooManyEntries();
        var paths = new string[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = items[i];
            paths[i] = item.IsOfType(StorageItemTypes.File) || item.IsOfType(StorageItemTypes.Folder)
                ? item.Path : string.Empty;
        }
        return paths;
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
