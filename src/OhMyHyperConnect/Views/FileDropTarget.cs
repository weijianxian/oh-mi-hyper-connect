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
                preview.Caption = $"发送到 {device.DeviceName}";
        };
        area.DragLeave += (_, _) => Clear();
        area.Unloaded += (_, _) => Clear();
        area.Drop += (_, args) =>
        {
            var device = highlighted;
            Clear();
            args.Handled = true;
            if (device is { Sender.CanEditFiles: true } && current() == device)
                drop(device, args);
            else
                args.AcceptedOperation = DataPackageOperation.None;
        };
        return area;

        void Clear()
        {
            hasFiles = null;
            highlighted = null;
            outline.Opacity = 0;
        }
    }
}
