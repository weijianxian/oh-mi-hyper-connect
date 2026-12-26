using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.Graphics.Imaging;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Devices;

internal sealed partial class RemoteFileWindow
{
    private const uint MaxImageEdge = 16_384;
    private const ulong MaxImagePixels = 16 * 1024 * 1024;
    private const int PreviewEdge = 2048;
    private readonly Button _preview = new Button { Content = "预览" }
        .Tip("预览 JPEG、PNG 图片或 UTF-8 文本（TXT、MD、LOG、CSV、JSON）");
    private readonly Button _closePreview = new Button { Content = "关闭预览" }.Tip("返回文件列表 (Esc)");
    private readonly Border _previewTitle = new Border().Centered();
    private readonly Border _previewBody = new();
    private readonly Grid _previewPane;
    private RemoteFileEntry? _previewEntry;

    private async void PreviewClicked(object sender, RoutedEventArgs args)
    {
        if (_closed || _selecting || _model.Busy || _previewEntry != null || _displayed is not { } page ||
            _list?.SelectedItem is not RemoteFileEntry { IsFolder: false } file) return;
        await _model.PreviewAsync(page, file, ShowPreviewAsync);
        if (_closed || !_model.Connected || _model.Busy || !ReferenceEquals(page, _displayed)) return;
        (_previewEntry == null ? _preview : _closePreview).Focus(FocusState.Programmatic);
    }

    private async Task ShowPreviewAsync(RemoteFilePreview preview, CancellationToken token)
    {
        var entry = preview.Entry;
        var title = FileTitle(new FileItem(new TransferFile(entry.Name, entry.Size))).Tip(entry.RelativePath);
        SoftwareBitmapSource? source = null;
        try
        {
            UIElement body;
            if (preview.Text is { } text)
            {
                // 文件内容只作为原生纯文本显示，保留换行和制表符。
                body = Page(new TextBlock
                {
                    Text = text.Length == 0 ? "此文本文件为空。" : text,
                    TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                });
            }
            else
            {
                source = await DecodeImageAsync(preview, token);
                body = new Image { Source = source, Stretch = Stretch.Uniform }.Named(entry.Name);
            }

            token.ThrowIfCancellationRequested();
            if (_closed || !_model.Connected || !ReferenceEquals(_model.Page, _displayed) ||
                !ReferenceEquals(_list?.SelectedItem, entry)) return;
            _previewTitle.Child = title;
            _previewBody.Child = body;
            _previewEntry = entry;
            source = null;
        }
        finally { source?.Dispose(); }
    }

    private static async Task<SoftwareBitmapSource> DecodeImageAsync(RemoteFilePreview preview, CancellationToken token)
    {
        var codec = preview.Kind switch
        {
            RemoteFilePreviewKind.Jpeg => BitmapDecoder.JpegDecoderId,
            RemoteFilePreviewKind.Png => BitmapDecoder.PngDecoderId,
            _ => throw new InvalidDataException()
        };
        SoftwareBitmapSource? source = null;
        try
        {
            using var stream = preview.Image!.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(codec, stream).AsTask(token);
            token.ThrowIfCancellationRequested();
            uint width = decoder.PixelWidth;
            uint height = decoder.PixelHeight;
            if (decoder.FrameCount != 1 || width is 0 or > MaxImageEdge || height is 0 or > MaxImageEdge ||
                (ulong)width * height > MaxImagePixels)
                throw new RemoteFileException("图片尺寸过大或包含多帧，请下载后查看。");

            // 解码时按原始方向等比采样，随后由系统应用 EXIF 方向。
            double scale = Math.Min(1, (double)PreviewEdge / Math.Max(width, height));
            var transform = new BitmapTransform
            {
                ScaledWidth = Math.Max(1u, (uint)(width * scale)),
                ScaledHeight = Math.Max(1u, (uint)(height * scale)),
                InterpolationMode = BitmapInterpolationMode.Linear
            };
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token);
            token.ThrowIfCancellationRequested();
            if (bitmap.PixelWidth is <= 0 or > PreviewEdge || bitmap.PixelHeight is <= 0 or > PreviewEdge)
                throw new InvalidDataException();
            source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap).AsTask(token);
            token.ThrowIfCancellationRequested();
            return source;
        }
        catch (Exception error)
        {
            source?.Dispose();
            token.ThrowIfCancellationRequested();
            if (error is RemoteFileException) throw;
            throw new RemoteFileException("无法解码此图片，请检查文件格式或刷新后重试。");
        }
    }

    private void ExitPreview()
    {
        ClearPreview();
        Update();
        _preview.Focus(FocusState.Programmatic);
    }

    private void ClearPreview()
    {
        if (_previewEntry == null) return;
        _previewEntry = null;
        _previewTitle.Child = null;
        if (_previewBody.Child is Image { Source: SoftwareBitmapSource source } image)
        {
            image.Source = null;
            source.Dispose();
        }
        else if (_previewBody.Child is ScrollViewer { Content: TextBlock text }) text.Text = "";
        _previewBody.Child = null;
    }
}
