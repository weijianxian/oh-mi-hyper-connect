// 独立实现。按篇导出及相对资源路径参考 micloud-cli 8f7f043 的 note/sync.ts 和 note/converter.ts。
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudNoteArchive
{
    private const int MaxArchiveFiles = 32;
    private const int MaxArchiveImageBytes = 64 * 1024 * 1024;
    private const string MarkdownImage = @"\[图片\]";

    private sealed class ArchiveSizeLimitException : Exception { }

    public Task<CloudNoteArchive> ReadNoteArchiveAsync(CloudServiceItem item, WriteNoteImage writeImage,
        CancellationToken cancellationToken) => ExecuteAsync(async token =>
    {
        var (entry, extra, content, title, heading) = await ReadNoteDetailAsync(item, token).ConfigureAwait(false);
        var session = _session ?? throw new CloudLoginRequiredException();
        var owner = CurrentNoteImageOwner(item, session);
        var files = VisibleNoteImages(owner, entry, extra, content, token, out var tag);
        var (markdown, positions, references) = NoteFormatter.Archive(entry, content, heading, files, token);
        if (owner == null || positions.Count == 0)
            return new CloudNoteArchive(markdown, new CloudNoteArchiveStats(0, references, 0));

        // 按正文顺序去重。清单里未引用的附件、正文中的字面占位和外部地址都不会产生请求。
        var requested = positions.Select(position => position.File).Distinct().Take(MaxArchiveFiles).ToArray();
        var version = new NoteImageVersion(item, tag, NoteImageContentHash(content), title);
        var names = new Dictionary<NoteImageFile, string?>();
        var remaining = MaxArchiveImageBytes;
        var saved = 0;
        foreach (var file in requested)
        {
            token.ThrowIfCancellationRequested();
            if (remaining == 0) break;
            if (file.Size > remaining) continue;
            await Task.Delay(300, token).ConfigureAwait(false);
            byte[]? bytes = null;
            try
            {
                bytes = await DownloadNoteImageAsync(session, file, token, Reserve).ConfigureAwait(false);
            }
            catch (ArchiveSizeLimitException)
            {
                // 只在响应头中提供了大小。本处保留标记，继续复核后面的较小图片。
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is CloudNoteImageException or InvalidDataException or OperationCanceledException or
                    HttpRequestException { StatusCode: < HttpStatusCode.InternalServerError and
                        not HttpStatusCode.TooManyRequests })
            {
                // 只隔离单张图片的读取错误。笔记权限、批次限流和本地写入错误交由上层处理。
                names.Add(file, null);
            }

            if (bytes != null)
            {
                try
                {
                    var extension = file.Mime switch
                    {
                        "image/png" => "png",
                        "image/jpeg" => "jpg",
                        "image/gif" => "gif",
                        _ => throw InvalidResponse()
                    };
                    var name = FormattableString.Invariant($"image-{saved + 1:D3}.{extension}");
                    token.ThrowIfCancellationRequested();
                    await writeImage(name, bytes, token).ConfigureAwait(false);
                    names.Add(file, name);
                    saved++;
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }

            // 本次复核同时授权下一张。最后一张写完后也要复核，避免将已撤权或不同版本的内容提交到本地。
            await Task.Delay(300, token).ConfigureAwait(false);
            if (!await MatchesNoteImagesAsync(session, owner, version, requested, token).ConfigureAwait(false))
                throw new InvalidDataException("导出期间笔记或图片已变更，请刷新后重试。");
        }

        var result = new StringBuilder(markdown.Length);
        var skipped = references - positions.Count;
        int start = 0, failed = 0;
        foreach (var (offset, file) in positions)
        {
            token.ThrowIfCancellationRequested();
            if (!names.TryGetValue(file, out var name)) skipped++;
            else if (name == null) failed++;
            else
            {
                result.Append(markdown, start, offset - start).Append("![图片](./").Append(name).Append(')');
                start = offset + MarkdownImage.Length;
            }
        }
        result.Append(markdown, start, markdown.Length - start);
        return new CloudNoteArchive(result.ToString(), new CloudNoteArchiveStats(saved, skipped, failed));

        void Reserve(int length)
        {
            // 响应头确认大小后、分配之前扣减。已读取但校验失败的字节也占本篇预算。
            if (length > remaining) throw new ArchiveSizeLimitException();
            remaining -= length;
        }
    }, cancellationToken);

    private sealed partial class NoteFormatter
    {
        private int _imageReferences;

        public static (string Markdown, List<(int Offset, NoteImageFile File)> Positions, int References)
            Archive(JsonElement entry, string content, string title, Dictionary<string, NoteImageFile?>? files,
                CancellationToken token)
        {
            var positions = new List<(int Offset, NoteImageFile File)>();
            var formatter = new NoteFormatter(markdown: true) { _imageFiles = files, _imagePositions = positions };
            var body = formatter.Format(entry, content, token);
            var markdown = AddMarkdownTitle(body, title);
            if (markdown.Length > 8 * 1024 * 1024) throw InvalidResponse();
            // 标题只会插在首个非空字符之前。按排版器记录的精确位置校对，不能靠搜索占位符配图。
            var prefix = markdown.Length - body.Length;
            var end = 0;
            for (var index = 0; index < positions.Count; index++)
            {
                var (offset, file) = positions[index];
                offset += prefix;
                if (offset < end || offset > markdown.Length - MarkdownImage.Length ||
                    !markdown.AsSpan(offset).StartsWith(MarkdownImage, StringComparison.Ordinal))
                    throw InvalidResponse();
                positions[index] = (offset, file);
                end = offset + MarkdownImage.Length;
            }
            return (markdown, positions, formatter._imageReferences);
        }
    }
}
