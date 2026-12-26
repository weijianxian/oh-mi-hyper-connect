using System.Text;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>可选的单文件读取能力。仅填充本次提供的缓冲区，文件复核通过后返回实际字节数。</summary>
public interface IRemoteFilePreviewSource : IRemoteFileSource
{
    Task<int> ReadPreviewAsync(int rootIndex, RemoteFileEntry file, Memory<byte> destination,
        CancellationToken token);
}

public enum RemoteFilePreviewKind { Jpeg, Png, Text }

public sealed class RemoteFilePreview : IDisposable
{
    public const int MaxImageBytes = 8 * 1024 * 1024;
    public const int MaxTextBytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly byte[] _bytes;

    public RemoteFileEntry Entry { get; }
    public RemoteFilePreviewKind Kind { get; }
    public string? Text { get; private set; }
    public Stream? Image { get; }

    public static RemoteFilePreviewKind? KindOf(RemoteFileEntry file) =>
        file.IsFolder ? null : Path.GetExtension(file.Name).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => RemoteFilePreviewKind.Jpeg,
            ".png" => RemoteFilePreviewKind.Png,
            ".txt" or ".md" or ".log" or ".csv" or ".json" => RemoteFilePreviewKind.Text,
            _ => null
        };

    internal static async Task<RemoteFilePreview> ReadAsync(IRemoteFilePreviewSource source, int rootIndex,
        RemoteFileEntry file, CancellationToken token)
    {
        var kind = KindOf(file) ?? throw new RemoteFileException("仅支持预览 JPEG、PNG 和 UTF-8 文本。");
        if (file.Size < 0) throw new InvalidDataException();
        if (kind == RemoteFilePreviewKind.Text && file.Size > MaxTextBytes)
            throw new RemoteFileException("文本超过 128 KiB，请下载后查看。");
        if (file.Size > MaxImageBytes) throw new RemoteFileException("图片超过 8 MiB，请下载后查看。");
        if (kind != RemoteFilePreviewKind.Text && file.Size == 0)
            throw new RemoteFileException("图片文件为空。");

        token.ThrowIfCancellationRequested();
        var bytes = new byte[(int)file.Size];
        try
        {
            int read = await source.ReadPreviewAsync(rootIndex, file, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (read != bytes.Length) throw new InvalidDataException();
            return new RemoteFilePreview(file, kind, bytes);
        }
        catch
        {
            Array.Clear(bytes);
            throw;
        }
    }

    private RemoteFilePreview(RemoteFileEntry file, RemoteFilePreviewKind kind, byte[] bytes)
    {
        Entry = file;
        Kind = kind;
        _bytes = bytes;
        if (kind == RemoteFilePreviewKind.Text)
        {
            Text = DecodeText(bytes);
            return;
        }

        if (kind == RemoteFilePreviewKind.Jpeg && bytes is not [0xff, 0xd8, 0xff, ..] ||
            kind == RemoteFilePreviewKind.Png && bytes is not [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..])
            throw new RemoteFileException("图片内容与扩展名不符，请刷新后重试。");
        Image = new MemoryStream(bytes, writable: false);
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        string text;
        try { text = Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new RemoteFileException("仅支持预览 UTF-8 编码的文本。"); }
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new RemoteFileException("文件含有非文本内容，无法预览。");
        return text;
    }

    public void Dispose()
    {
        Image?.Dispose();
        Array.Clear(_bytes);
        Text = null;
    }
}
