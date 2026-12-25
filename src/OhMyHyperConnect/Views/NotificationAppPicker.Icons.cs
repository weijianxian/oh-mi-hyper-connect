using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.Core.Devices;
using Windows.Graphics.Imaging;

namespace OhMyHyperConnect.Views;

internal sealed partial class NotificationAppPicker
{
    private const int IconDecodeEdge = 96;

    private void ClearIcons()
    {
        foreach (var item in _entries.Values)
        {
            if (item.Icon.Source is not SoftwareBitmapSource source) continue;
            item.Icon.Source = null;
            item.Icon.Visibility = Visibility.Collapsed;
            source.Dispose();
        }
    }

    private async Task ShowIconsAsync(IReadOnlyList<RecentPhoneApp> apps)
    {
        // 文字和勾选先可用，串行解码只保留小尺寸像素。列表筛选或排序不改变图标归属。
        int remaining = RecentPhoneApp.MaxTotalIconBytes;
        foreach (var app in apps)
        {
            _token.ThrowIfCancellationRequested();
            var png = app.IconPng;
            if (png.IsEmpty || png.Length > RecentPhoneApp.MaxIconBytes || png.Length > remaining ||
                !_entries.TryGetValue(app.PackageName, out var item) || !item.Recent || item.Icon.Source != null)
                continue;
            remaining -= png.Length;

            SoftwareBitmapSource? source = null;
            try
            {
                using var bitmap = await DecodeIconAsync(png, _token);
                _token.ThrowIfCancellationRequested();
                if (bitmap == null) continue;
                source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bitmap).AsTask(_token);
                _token.ThrowIfCancellationRequested();
                item.Icon.Source = source;
                item.Icon.Visibility = Visibility.Visible;
                source = null;
            }
            catch (Exception) when (!_token.IsCancellationRequested)
            {
                // 单个图标损坏时保留文字，继续显示其余应用。
            }
            finally { source?.Dispose(); }
        }
    }

    private static async Task<SoftwareBitmap?> DecodeIconAsync(ReadOnlyMemory<byte> png, CancellationToken token)
    {
        using var input = MemoryMarshal.TryGetArray(png, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(png.ToArray(), writable: false);
        using var stream = input.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream).AsTask(token);
        token.ThrowIfCancellationRequested();
        uint width = decoder.PixelWidth;
        uint height = decoder.PixelHeight;
        if (decoder.FrameCount != 1 || !RecentPhoneApp.IsSupportedIconSize(width, height)) return null;

        double scale = Math.Min(1, (double)IconDecodeEdge / Math.Max(width, height));
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1u, (uint)(width * scale)),
            ScaledHeight = Math.Max(1u, (uint)(height * scale)),
            InterpolationMode = BitmapInterpolationMode.Linear
        };
        var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(token);
        if (bitmap.PixelWidth is > 0 and <= IconDecodeEdge && bitmap.PixelHeight is > 0 and <= IconDecodeEdge)
            return bitmap;
        bitmap.Dispose();
        return null;
    }
}
