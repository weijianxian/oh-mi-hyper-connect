using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Devices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class TransferHistory
{
    private static Guid ImageCodec(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => BitmapDecoder.JpegDecoderId,
        ".png" => BitmapDecoder.PngDecoderId,
        ".bmp" => BitmapDecoder.BmpDecoderId,
        _ => Guid.Empty
    };

    private static void AddCopyImageButton(Panel actions, SavedFile saved, Func<Button, Task> copy)
    {
        if (ImageCodec(saved.Path) == Guid.Empty) return;
        var image = new Button { Style = Style("SubtleButtonStyle"), Content = Glyph("\uEB9F", 16) }
            .Named($"复制图片 {Path.GetFileName(saved.Path)}").Tip("复制图片");
        image.Click += async (_, _) => await copy(image);
        actions.Children.Add(image);
    }

    // 在同一批 StorageItems 准备完成后追加位图。失败时整次放弃，由用户决定是否改用复制文件。
    private static async Task<string?> AddCopyImageAsync(DataPackage data, SavedFile[] selection, CancellationToken token)
    {
        if (selection is not [var saved]) return "请一次复制一张图片。";
        var codec = ImageCodec(saved.Path);
        if (codec == Guid.Empty) return "仅支持复制 JPEG、PNG 和 BMP 图片。";

        if (saved.Stamp is not { } stamp) throw new InvalidDataException();
        var (bitmap, error) = await Task.Run(() => ReadSavedImageAsync(saved.Path, codec, stamp, token), token);
        token.ThrowIfCancellationRequested();
        if (bitmap == null) return error ?? "无法解码图片或尺寸超限，请改用「复制文件」。";
        data.SetBitmap(bitmap);
        return null;
    }

    private static async Task<(RandomAccessStreamReference? Bitmap, string? Error)> ReadSavedImageAsync(
        string path, Guid codec, FileSourceStamp stamp, CancellationToken token)
    {
        // PrepareFilesAsync 已复核完整落盘身份，文件和父目录的防替换句柄一直持有到剪贴板提交。
        token.ThrowIfCancellationRequested();
        if (stamp.Length == 0) return (null, "图片文件为空。");
        if (stamp.Length > ClipboardContent.MaxImageBytes) return (null, "图片超过 8 MiB，请改用「复制文件」。");

        var bytes = new byte[(int)stamp.Length];
        try
        {
            await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                VerifyImageSource(input, stamp);
                await input.ReadExactlyAsync(bytes, token);
                token.ThrowIfCancellationRequested();
                VerifyImageSource(input, stamp);
            }
            return (await WindowsTextClipboard.CreateBitmapReferenceAsync(bytes, codec, token), null);
        }
        finally { Array.Clear(bytes); }
    }

    private static void VerifyImageSource(FileStream input, FileSourceStamp stamp)
    {
        if (input.Length != stamp.Length ||
            File.GetLastWriteTimeUtc(input.SafeFileHandle).ToFileTimeUtc() != stamp.LastWrite)
            throw new InvalidDataException();
    }
}
