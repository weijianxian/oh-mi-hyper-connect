using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private sealed class NoteOrigin(WeakReference<XiaomiDriveSession> session, string? tag,
        DateTimeOffset? modified, string title, string? firstLine)
    {
        public WeakReference<XiaomiDriveSession> Session { get; } = session;
        public string? Tag { get; } = tag;
        public DateTimeOffset? Modified { get; } = modified;
        public string? TitleHash { get; } = title.Length == 0 ? null : NoteImageContentHash(title);
        public string? FirstLine { get; } = firstLine;
        public NoteRevision? Detail;
    }

    private sealed record NoteRevision(string? Tag, DateTimeOffset? Modified, string ContentHash);

    private static string CheckNoteVersion(NoteOrigin? origin, JsonElement entry, string title, string content,
        string? tag, DateTimeOffset? modified, CancellationToken token)
    {
        // 无显式标题时只从这次详情取首行。列表摘要可能来自已被用户移除的旧正文。
        var heading = title;
        if (heading.Length == 0)
        {
            var text = NoteText(entry, content, token).AsSpan().Trim();
            var end = text.IndexOfAny('\r', '\n');
            var first = end < 0 ? text : text[..end];
            heading = first.IsEmpty ? "无标题笔记" : NotePreview(first, 80);
        }
        if (origin == null) return heading;

        token.ThrowIfCancellationRequested();
        var titleHash = title.Length == 0 ? null : NoteImageContentHash(title);
        if (origin.TitleHash != titleHash || origin.FirstLine != null && origin.FirstLine != heading)
            throw NoteChanged();

        // 旧列表可能省略版本。首次读取后仅保留版本和正文摘要，后续预览和导出都要匹配。
        var revision = new NoteRevision(tag, modified, NoteImageContentHash(content));
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref origin.Detail, revision, null) is { } previous && previous != revision)
            throw NoteChanged();
        return heading;
    }

    private static InvalidDataException NoteChanged() => new("笔记标题或正文已变更，请刷新笔记后重试。");
}
