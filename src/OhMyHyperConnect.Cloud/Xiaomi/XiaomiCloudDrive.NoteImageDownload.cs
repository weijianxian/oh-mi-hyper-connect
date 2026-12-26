// 独立实现。普通笔记图片的读取路径与参数参考 xiaomi-interconnect da220f1 和 micloud-cli 8f7f043。
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OhMyHyperConnect.Core.Cloud;
using Windows.Graphics.Imaging;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private async Task<byte[]> DownloadNoteImageAsync(XiaomiDriveSession session, NoteImageFile file,
        CancellationToken token, Action<int>? reserveBytes = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var path = FormattableString.Invariant($"/file/full?type=note_img&fileid={Uri.EscapeDataString(file.Id)}&ts={now}");
        var uri = new Uri(Cloud, path);
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            CheckSession();
            // 登录票据只发送到固定读取接口，后续每一跳都必须是受信任的 HTTPS 存储节点。
            var cookie = redirects == 0 ? $"userId={session.UserId}; serviceToken={session.ServiceToken}" : null;
            using var response = await SendAsync(uri, timeout.Token, cookie).ConfigureAwait(false);
            if (redirects == 0 && ResponseCookies(response, uri).GetCookies(uri)["userId"] is { } user &&
                user.Value != session.UserId) throw new CloudEncryptionException(isUnconfirmed: true);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                if (redirects == 0)
                {
                    var root = await ReadAsync(ChildrenPath("0", 1, 1), timeout.Token, isItem: false)
                        .ConfigureAwait(false);
                    ValidateRoot(root);
                }
                throw new CloudNoteImageException("当前图片访问受限，请刷新笔记后重试。");
            }
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next))
                    throw InvalidResponse();
                uri = MediaStorageUri(next.AbsoluteUri);
                continue;
            }
            RequireOk(response);
            var headers = response.Content.Headers;
            var length = headers.ContentLength ?? file.Size;
            if (length is null or <= 0 or > MaxNoteImageBytes || file.Size is { } size && length != size ||
                headers.NonValidated.Contains("Content-Range") ||
                headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                !string.Equals(headers.ContentType?.MediaType, file.Mime, StringComparison.OrdinalIgnoreCase))
                throw new CloudNoteImageException("图片的类型或大小与笔记记录不符。");

            reserveBytes?.Invoke((int)length.Value);
            var bytes = new byte[(int)length.Value];
            try
            {
                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                await stream.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
                if (await stream.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false) != 0 ||
                    !MatchesMediaHash(bytes, file.Sha1))
                    throw new CloudNoteImageException("图片完整性校验失败，请刷新笔记后重试。");
                await CheckNoteImageAsync(bytes, file.Mime, timeout.Token).ConfigureAwait(false);
                CheckSession();
                return bytes;
            }
            catch (Exception error)
            {
                CryptographicOperations.ZeroMemory(bytes);
                timeout.Token.ThrowIfCancellationRequested();
                if (error is IOException or HttpRequestException)
                    throw new CloudNoteImageException("图片读取中断，请重试。");
                throw;
            }
        }
        throw new CloudNoteImageException("图片存储地址跳转过多。");

        void CheckSession()
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(session, _session) || session.ServiceExpires <= DateTimeOffset.UtcNow)
                throw NoteImageChanged();
        }
    }

    private static async Task CheckNoteImageAsync(byte[] bytes, string mime, CancellationToken token)
    {
        var codec = mime switch
        {
            "image/png" when bytes is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..,
                0, 0, 0, 0, 0x49, 0x45, 0x4e, 0x44, 0xae, 0x42, 0x60, 0x82] => BitmapDecoder.PngDecoderId,
            "image/jpeg" when bytes is [0xff, 0xd8, 0xff, .., 0xff, 0xd9] => BitmapDecoder.JpegDecoderId,
            "image/gif" when bytes is [.., 0x3b] &&
                (bytes.AsSpan().StartsWith("GIF87a"u8) || bytes.AsSpan().StartsWith("GIF89a"u8)) =>
                BitmapDecoder.GifDecoderId,
            _ => throw new CloudNoteImageException("图片格式不符或文件不完整。")
        };
        try
        {
            using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(codec, stream).AsTask(token).ConfigureAwait(false);
            if (decoder.FrameCount != 1)
                throw new CloudNoteImageException("只能预览单帧图片。");
            if (decoder.PixelWidth is 0 or > 16384 || decoder.PixelHeight is 0 or > 16384 ||
                (ulong)decoder.PixelWidth * decoder.PixelHeight > 12UL * 1024 * 1024)
                throw new CloudNoteImageException("图片尺寸超出预览范围。");
        }
        catch (Exception error) when (error is COMException or ArgumentException or NotSupportedException ||
            (uint)error.HResult >> 16 == 0x8898)
        {
            token.ThrowIfCancellationRequested();
            throw new CloudNoteImageException("Windows 无法识别这张图片。");
        }
    }
}
