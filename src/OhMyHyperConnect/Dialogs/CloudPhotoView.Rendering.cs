using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace OhMyHyperConnect.Dialogs;

internal sealed partial class CloudPhotoView
{
    private const int MaxOverviewPixels = 4 * 1024 * 1024;
    private const int MaxDetailWidth = 4096;
    private const int MaxDetailHeight = 3072;
    private SoftwareBitmapSource? _overview;
    private SoftwareBitmapSource? _detail;
    private BitmapDecoder? _decoder;
    private Task _rendering = Task.CompletedTask;
    private int _revision;
    private uint _width;
    private uint _height;
    private double _overviewScale;
    private Rect _frame;

    private double ViewWidth => Math.Round(_surface.ActualWidth * _dpi);
    private double ViewHeight => Math.Round(_surface.ActualHeight * _dpi);
    private bool CanDraw => !_closed.IsCancellationRequested && _overview != null && ViewWidth > 0 && ViewHeight > 0;
    private double FitZoom => Math.Min(ViewWidth / _width, ViewHeight / _height);

    internal async Task ShowAsync(IRandomAccessStream stream, bool original, CancellationToken token,
        bool allowJpegCopy = false)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
        token.ThrowIfCancellationRequested();
        var width = decoder.OrientedPixelWidth;
        var height = decoder.OrientedPixelHeight;
        if (width is 0 or > 131072 || height is 0 or > 131072 || (ulong)width * height > 256UL * 1024 * 1024)
            throw new InvalidDataException("图片尺寸超出查看范围。");
        var canSaveJpeg = original && allowJpegCopy && decoder.FrameCount == 1;

        // 拖动时只移动一张有界的全图。即使是长截图也同时限制边长和像素总数。
        var edge = _root == null ? 1600 : Math.Clamp(Math.Max(View.Width, _surface.Height) * _dpi * 1.5, 1600, 4096);
        var scale = BoundedScale(width, height, edge, MaxOverviewPixels);
        var overview = await DecodeAsync(decoder, Transform(decoder, scale), token);
        if (token.IsCancellationRequested)
        {
            overview.Dispose();
            token.ThrowIfCancellationRequested();
        }
        Clear();
        _overview = overview;
        _width = width;
        _height = height;
        _overviewScale = scale;
        // 原件可继续按视口读取或另存。缩略图流在本次调用后即关闭。
        CanSaveJpeg = canSaveJpeg;
        _decoder = original && (scale < 1 || canSaveJpeg) ? decoder : null;
        var dimensions = $"{(original ? "原图" : "预览")} · {width} × {height}";
        _info.Text = _metadata.Length == 0 ? dimensions : $"{dimensions} · {_metadata}";
        _info.Visibility = _surface.Visibility = _tools.Visibility = Visibility.Visible;
        Fit();
    }

    private static double BoundedScale(uint width, uint height, double edge, int pixels) =>
        Math.Min(1, Math.Min(edge / Math.Max(width, height), Math.Sqrt(pixels / ((double)width * height))));

    private static uint Scaled(uint length, double scale) => Math.Max(1u, (uint)(length * scale));

    // BitmapTransform 先按源图方向缩放，再应用 EXIF 旋转和翻转，最后按转正后的坐标裁切。
    private static BitmapTransform Transform(BitmapDecoder decoder, double scale) => new()
    {
        ScaledWidth = Scaled(decoder.PixelWidth, scale),
        ScaledHeight = Scaled(decoder.PixelHeight, scale),
        InterpolationMode = BitmapInterpolationMode.Linear
    };

    private static async Task<SoftwareBitmapSource> DecodeAsync(BitmapDecoder decoder, BitmapTransform transform,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token);
        token.ThrowIfCancellationRequested();
        var source = new SoftwareBitmapSource();
        try
        {
            await source.SetBitmapAsync(bitmap).AsTask(token);
            token.ThrowIfCancellationRequested();
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private void ArrangeImage()
    {
        _revision++;
        if (!CanDraw || _overview == null) return;
        if (_fit) _zoom = FitZoom;
        var width = _width * _zoom;
        var height = _height * _zoom;
        var left = Origin(ViewWidth, width, ref _centerX);
        var top = Origin(ViewHeight, height, ref _centerY);
        _frame = new Rect(left, top, width, height);
        _percent.Text = $"{_zoom * 100:0.#}%";
        Draw(_overview, _frame);
        _detail?.Dispose();
        _detail = null;
        _detailError.Visibility = Visibility.Collapsed;
        if (_decoder != null && _overviewScale < 1 && _zoom > _overviewScale && _rendering.IsCompleted)
            _rendering = RenderDetailAsync();
    }

    private double Origin(double viewport, double length, ref double center)
    {
        var start = length <= viewport ? (viewport - length) / 2 :
            Math.Clamp(viewport / 2 - center * _zoom, viewport - length, 0);
        center = (viewport / 2 - start) / _zoom;
        return Math.Round(start);
    }

    private void Draw(SoftwareBitmapSource source, Rect frame)
    {
        Canvas.SetLeft(_image, frame.X / _dpi);
        Canvas.SetTop(_image, frame.Y / _dpi);
        _image.Width = frame.Width / _dpi;
        _image.Height = frame.Height / _dpi;
        _image.Source = source;
    }

    private async Task RenderDetailAsync()
    {
        // 一个解码器只允许一个读取。连续滚轮、平移或 DPI 变化只交付最后一次视口的结果。
        while (CanDraw && _decoder is { } decoder && _zoom > _overviewScale)
        {
            var revision = _revision;
            try
            {
                await Task.Delay(90, _closed);
                if (revision != _revision) continue;
                var scale = Math.Min(1, _zoom);
                var width = Scaled(_width, scale);
                var height = Scaled(_height, scale);
                var (x, w) = VisibleRange(_frame.X, _frame.Width, ViewWidth, width);
                var (y, h) = VisibleRange(_frame.Y, _frame.Height, ViewHeight, height);
                if (w > MaxDetailWidth || h > MaxDetailHeight) throw new InvalidDataException();
                var transform = Transform(decoder, scale);
                transform.Bounds = new BitmapBounds { X = x, Y = y, Width = w, Height = h };
                var source = await DecodeAsync(decoder, transform, _closed);
                if (revision != _revision || _closed.IsCancellationRequested)
                {
                    source.Dispose();
                    continue;
                }
                _detail = source;
                var dx = _frame.Width / width;
                var dy = _frame.Height / height;
                Draw(source, new Rect(_frame.X + x * dx, _frame.Y + y * dy, w * dx, h * dy));
            }
            catch (Exception)
            {
                if (revision != _revision) continue;
                if (!_closed.IsCancellationRequested) _detailError.Visibility = Visibility.Visible;
            }
            return;
        }
    }

    private static (uint Start, uint Length) VisibleRange(double origin, double extent, double viewport, uint pixels)
    {
        var start = Math.Clamp(Math.Floor(-origin * pixels / extent), 0, pixels - 1);
        var end = Math.Clamp(Math.Ceiling((viewport - origin) * pixels / extent), start + 1, pixels);
        return ((uint)start, (uint)(end - start));
    }

    internal void Clear()
    {
        _revision++;
        CanSaveJpeg = false;
        _decoder = null;
        if (_dragPointer != null)
        {
            _dragPointer = null;
            _surface.ReleasePointerCaptures();
        }
        _info.Text = _metadata;
        _info.Visibility = _metadata.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _surface.Visibility = _tools.Visibility = _detailError.Visibility = Visibility.Collapsed;
        _image.Source = null;
        _overview?.Dispose();
        _overview = null;
        _detail?.Dispose();
        _detail = null;
    }

    internal async Task StopAsync()
    {
        Detach();
        Clear();
        await _rendering;
    }
}
