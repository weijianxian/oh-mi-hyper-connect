using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Cloud;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace OhMyHyperConnect.Dialogs;

internal sealed partial class CloudPhotoView
{
    // BGRA 工作位图最多 64 MiB。长图另限边长，编码结果直接写入目标目录。
    private const int MaxJpegPixels = 16 * 1024 * 1024;
    private const int MaxJpegEdge = 16384;

    internal bool CanSaveJpeg { get; private set; }

    internal async Task<string?> SaveJpegAsync(string sourceName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CanSaveJpeg || _decoder is not { } decoder) throw new InvalidOperationException();
        var scale = BoundedScale(_width, _height, MaxJpegEdge, MaxJpegPixels);
        var size = $"{Scaled(_width, scale)} × {Scaled(_height, scale)}";
        var picker = new FolderPicker(View.XamlRoot.ContentIslandEnvironment.AppWindowId)
        {
            Title = scale < 1 ? $"另存 JPEG 副本（缩小至 {size}）" : $"另存 JPEG 副本（{size}）",
            CommitButtonText = "保存到此文件夹"
        };
        var folder = await picker.PickSingleFolderAsync().AsTask(token);
        token.ThrowIfCancellationRequested();
        if (folder == null) return null;
        var path = folder.Path;
        if (!Path.IsPathFullyQualified(path)) throw new IOException();

        // 暂停细节读取并释放上一次的裁切图。缩放和平移仍可使用概览，原件流只交给一个读取者。
        _decoder = null;
        try
        {
            ArrangeImage();
            await _rendering;
            token.ThrowIfCancellationRequested();
            return await Task.Run(() => WriteJpegAsync(decoder, scale, path, sourceName, token), token);
        }
        finally
        {
            if (!_closed.IsCancellationRequested && _overview != null)
            {
                _decoder = decoder;
                ArrangeImage();
            }
        }
    }

    private static async Task<string> WriteJpegAsync(BitmapDecoder decoder, double scale, string folder,
        string sourceName, CancellationToken token)
    {
        var fileName = Path.ChangeExtension(sourceName, ".jpg");
        if (fileName.Length <= 4 || !CloudEntry.IsValidName(fileName)) fileName = "照片.jpg";
        var temporary = Path.Join(folder, $".omhc-{Guid.NewGuid():N}.tmp");
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            65536, FileOptions.Asynchronous);
        try
        {
            await using (output)
            using (var stream = output.AsRandomAccessStream())
            {
                token.ThrowIfCancellationRequested();
                using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                    Transform(decoder, scale), ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.ColorManageToSRgb).AsTask(token);
                token.ThrowIfCancellationRequested();
                if (bitmap.PixelWidth != Scaled(decoder.OrientedPixelWidth, scale) ||
                    bitmap.PixelHeight != Scaled(decoder.OrientedPixelHeight, scale))
                    throw new InvalidDataException();

                // 只写转正后的像素，避免复制原件的方向标记和位置等元数据。
                var options = new BitmapPropertySet
                {
                    { "ImageQuality", new BitmapTypedValue(0.92f, PropertyType.Single) }
                };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream, options).AsTask(token);
                token.ThrowIfCancellationRequested();
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync().AsTask(token);
                if (stream.Size == 0) throw new InvalidDataException();
            }
            for (var copy = 0; ; copy++)
            {
                token.ThrowIfCancellationRequested();
                var name = copy == 0 ? fileName : CloudEntry.CopyName(fileName, copy);
                var target = Path.Join(folder, name);
                try
                {
                    File.Move(temporary, target, overwrite: false);
                    return target;
                }
                catch (IOException) when (File.Exists(target) || Directory.Exists(target))
                {
                    // 同名时只更换提交路径，复用已编码的文件。
                }
            }
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
