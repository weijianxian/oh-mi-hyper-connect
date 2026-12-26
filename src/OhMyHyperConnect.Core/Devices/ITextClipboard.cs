using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public interface ITextClipboard
{
    const int MaxTextBytes = 60 * 1024;

    /// <summary>只报告订阅后由本机新复制的文本。远端写入不触发该事件。</summary>
    event Action<string>? TextCopied;

    Task SetTextAsync(string text, CancellationToken cancellationToken);
}

/// <summary>仅在用户已开启该设备的剪贴板互通时生效。缺省仅同步纯文本。</summary>
public readonly record struct ClipboardOptions(bool Images = false, bool Html = false);

/// <summary>一次复制的文本及可选 HTML，或一张图片。发出 PNG，接收 PNG、JPEG 或 BMP。发布后不得修改缓冲区。</summary>
public sealed class ClipboardContent(string? text = null, string? html = null, ReadOnlyMemory<byte> image = default)
{
    public const int MaxImageBytes = 8 * 1024 * 1024;
    public string? Text { get; } = text;
    public string? Html { get; } = html;
    public ReadOnlyMemory<byte> Image { get; } = image;

    public ClipboardContent? For(ClipboardOptions options)
    {
        if (options.Images && Image.Length is > 0 and <= MaxImageBytes)
            return Text == null && Html == null ? this : new(image: Image);
        var allowedHtml = options.Html ? Html : null;
        if (Text == null && allowedHtml == null) return null;
        return Image.IsEmpty && allowedHtml == Html ? this : new(Text, allowedHtml);
    }
}

public delegate Task ClipboardWrite(ClipboardContent content, CancellationToken cancellationToken);

public interface IContentClipboard : ITextClipboard
{
    /// <summary>在 UI 线程订阅和释放。只向当前订阅交付启用后新复制且允许共享的格式。</summary>
    IDisposable Subscribe(ClipboardOptions options, Action<ClipboardContent> copied);

    /// <summary>收到远端公告时记住本机版本。拉取期间发生过任何本机复制则跳过此次写入。</summary>
    ClipboardWrite PrepareWrite();
}

public interface IClipboardContentTransport
{
    Task SyncClipboardAsync(TransferDevice device, ClipboardOptions options,
        IAsyncEnumerable<ClipboardContent> outgoing, Func<ClipboardWrite> prepareWrite,
        Action ready, CancellationToken cancellationToken);
}
