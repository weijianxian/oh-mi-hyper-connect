// 独立实现。笔记接口字段、分页和正文格式参考 micloud-cli 8f7f043（AGPL-3.0-only）。
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private const string NoteListPath = "/note/full/page/";

    public Task<CloudServicePage> ListNotesAsync(string? page, CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var session = _session ?? throw new CloudLoginRequiredException();
            _noteFolders.TryGetValue(session, out var previous);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var path = FormattableString.Invariant($"{NoteListPath}?limit=50&ts={now}");
            if (!string.IsNullOrEmpty(page))
                path += "&syncTag=" + Uri.EscapeDataString(CheckedNoteTag(page));
            var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
            var next = NextNoteTag(data, page);
            // 本次读取可能续期。新授权只能从当前响应开始积累文件夹信息。
            if (!ReferenceEquals(session, _session))
            {
                session = _session ?? throw new CloudLoginRequiredException();
                previous = null;
            }
            var unavailable = new HashSet<string>(StringComparer.Ordinal);
            var folders = ReadNoteFolders(data, page, next, previous, unavailable, token);

            var items = new List<CloudServiceItem>();
            var listSession = new WeakReference<XiaomiDriveSession>(session);
            var protectedCount = 0;
            var incompleteFolders = 0;
            var requiresVerification = false;
            var hasIntegrityFailure = false;
            foreach (var entry in NoteRows(data, "entries"))
            {
                token.ThrowIfCancellationRequested();
                if (IsNoteFolder(entry)) continue;
                if (IsRemoved(entry))
                {
                    Hide(entry);
                    continue;
                }
                if (!CheckNoteAccess(entry, out var extra, out var folderId, skipRestricted: true))
                {
                    Hide(entry);
                    protectedCount++;
                    continue;
                }
                // 文件夹可能在尚未读取的后页。缺少父链的笔记不计入受保护数量，也不触发验证。
                var access = folders.Resolve(folderId, out var folderName);
                if (access != NoteFolderAccess.Visible)
                {
                    Hide(entry);
                    if (access == NoteFolderAccess.Incomplete) incompleteFolders++;
                    else protectedCount++;
                    continue;
                }
                try
                {
                    var validTag = TryNoteImageTag(entry, out var tag);
                    var item = ParseNoteItem(entry, extra, folderId, folderName, listSession, tag, token);
                    if (!item.IsProtected && validTag && AllowsNoteImages(entry, extra))
                        _noteImageOwners.Add(item, new NoteImageOwner(listSession, tag, NoteImageFiles(entry, token)));
                    items.Add(item);
                }
                catch (CloudVerificationRequiredException)
                {
                    Hide(entry);
                    protectedCount++;
                    requiresVerification = true;
                }
                catch (CloudContentIntegrityException)
                {
                    Hide(entry);
                    protectedCount++;
                    hasIntegrityFailure = true;
                }
            }
            folders.FinishPage();
            // 文件夹独占一页时也要记住它。失败、取消或过期的请求不能写回名称。
            lock (_state)
            {
                token.ThrowIfCancellationRequested();
                _noteFolders.TryGetValue(session, out var current);
                if (!ReferenceEquals(session, _session) || !ReferenceEquals(previous, current))
                    throw IncompleteList();
                _noteFolders.AddOrUpdate(session, folders);
            }
            return new CloudServicePage(items, next, protectedCount)
            {
                RequiresVerification = requiresVerification,
                HasIntegrityFailure = hasIntegrityFailure,
                InvalidCount = incompleteFolders
            };

            void Hide(JsonElement entry)
            {
                // 受限条目仅用有效标识撤下同一分页链中的重复项。
                try
                {
                    if (Field(entry, "id") is { } id) unavailable.Add(CheckedId(id));
                }
                catch (InvalidDataException) { }
                if (unavailable.Count > 50_000) throw IncompleteList();
            }
        }, cancellationToken);

    public Task<string> ReadNoteAsync(CloudServiceItem item, CancellationToken cancellationToken) =>
        ReadNoteAsync(item, markdown: false, cancellationToken);

    public Task<string> ReadNoteMarkdownAsync(CloudServiceItem item, CancellationToken cancellationToken) =>
        ReadNoteAsync(item, markdown: true, cancellationToken);

    private async Task<(JsonElement Entry, JsonElement Extra, string Content, string Title, string Heading)>
        ReadNoteDetailAsync(CloudServiceItem item, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var path = FormattableString.Invariant($"/note/note/{CheckedId(item.Id)}/?ts={now}");
        var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
        var entry = Property(data, "entry", JsonValueKind.Object);
        CheckNoteAccess(entry, out var extra, out var folderId);
        if (Required(entry, "id") != item.Id || IsNoteFolder(entry))
            throw NoteChanged();
        // 续期与内容变更可能同时发生。已知版本冲突不能当成单纯续期自动重试。
        _noteOwners.TryGetValue(item, out var origin);
        TryNoteImageTag(entry, out var tag);
        var modified = OptionalNoteTime(entry, "modifyDate");
        if (origin != null && (origin.Tag != null && origin.Tag != tag ||
            origin.Modified != null && modified != null && origin.Modified != modified))
            throw NoteChanged();
        CheckNoteFolder(folderId, item);
        if (item.IsProtected && !HasRecordEnvelope(entry))
            throw new CloudEncryptionException(isUnconfirmed: true);
        var title = NoteTitle(entry, extra, token);
        var content = ReadNoteContent(entry, preview: false);
        var heading = CheckNoteVersion(origin, entry, title, content, tag, modified, token);
        return (entry, extra, content, title, heading);
    }

    private Task<string> ReadNoteAsync(CloudServiceItem item, bool markdown, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        return ExecuteAsync(async token =>
        {
            var (entry, _, content, _, heading) = await ReadNoteDetailAsync(item, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!markdown) return NoteText(entry, content, token);
            return NoteFormatter.Markdown(entry, content, heading, token);
        }, cancellationToken);
    }

    private static string CheckedNoteTag(string tag) =>
        !string.IsNullOrWhiteSpace(tag) && tag.Length <= 4096 && !tag.Any(char.IsControl)
            ? tag : throw InvalidResponse();

    private static string? NextNoteTag(JsonElement data, string? page)
    {
        var hasFlag = data.TryGetProperty("lastPage", out var last);
        if (hasFlag && last.ValueKind == JsonValueKind.True) return null;
        if (hasFlag && last.ValueKind != JsonValueKind.False) throw InvalidResponse();
        var tag = Field(data, "syncTag");
        if (string.IsNullOrEmpty(tag)) return hasFlag ? throw IncompleteList() : null;
        return tag == page ? throw IncompleteList() : CheckedNoteTag(tag);
    }

    private static bool IsNoteFolder(JsonElement entry) =>
        string.Equals(Field(entry, "type"), "folder", StringComparison.OrdinalIgnoreCase);

    private bool CheckNoteAccess(JsonElement entry, out JsonElement extra, out string? folderId,
        bool skipRestricted = false, bool allowRecordEnvelope = true)
    {
        extra = default;
        folderId = null;
        if (!CheckServiceAccess(entry, skipRestricted, allowRecordEnvelope)) return false;
        // 小米笔记的私密文件夹固定为 2，接口可能返回数字或字符串。
        folderId = NoteFolderId(entry);
        if (folderId == "2")
            return skipRestricted ? false : throw new CloudItemAccessException();
        if (entry.TryGetProperty("setting", out var setting) && setting.ValueKind != JsonValueKind.Null &&
            !CheckServiceAccess(setting, skipRestricted)) return false;
        if (!entry.TryGetProperty("extraInfo", out extra) || extra.ValueKind == JsonValueKind.Null)
            return true;
        if (extra.ValueKind == JsonValueKind.String)
        {
            var json = extra.GetString();
            if (string.IsNullOrWhiteSpace(json)) return true;
            try
            {
                extra = JsonElement.Parse(json, new JsonDocumentOptions
                {
                    MaxDepth = 32,
                    AllowDuplicateProperties = false
                });
            }
            catch (JsonException)
            {
                throw InvalidResponse();
            }
        }
        return CheckServiceAccess(extra, skipRestricted);
    }

    private string ReadNoteContent(JsonElement entry, bool preview)
    {
        using var record = HasRecordEnvelope(entry) ? OpenRecord(CloudService.Notes, entry) : null;
        if (preview)
        {
            var snippet = Field(entry, "snippet") ?? "";
            // 受保护的摘要可以为空，不能回退到未经验证的原始正文。
            if (record != null) return snippet.Length == 0 ? "" : record.DecryptText(snippet);
            return string.IsNullOrWhiteSpace(snippet) ? Field(entry, "content") ?? "" : snippet;
        }
        var content = Property(entry, "content", JsonValueKind.String).GetString()!;
        return record is null || content.Length == 0 ? content : record.DecryptText(content);
    }

    private static string NoteTitle(JsonElement entry, JsonElement extra, CancellationToken token)
    {
        var title = extra.ValueKind == JsonValueKind.Object ? Field(extra, "title") : null;
        if (string.IsNullOrWhiteSpace(title)) title = Field(entry, "subject");
        return NoteText(entry, title ?? "", token).Trim();
    }

    private CloudServiceItem ParseNoteItem(JsonElement entry, JsonElement extra, string? folderId,
        string? folderName, WeakReference<XiaomiDriveSession> session, string? tag, CancellationToken token)
    {
        var id = CheckedId(Required(entry, "id"));
        var text = NoteText(entry, ReadNoteContent(entry, preview: true), token).Trim();
        var title = NoteTitle(entry, extra, token);
        var name = title;
        if (name.Length == 0)
        {
            var end = text.IndexOfAny(['\r', '\n']);
            name = end < 0 ? text : text[..end];
            text = end < 0 ? "" : text[end..].TrimStart();
        }
        var summary = text.Length == 0 || text == name ? null : NotePreview(text, 120);
        var modified = ServiceTime(entry, "modifyDate", "createDate");
        var created = OptionalNoteTime(entry, "createDate");
        var pinned = entry.TryGetProperty("setting", out var setting) && setting.ValueKind == JsonValueKind.Object
            ? OptionalNoteTime(setting, "stickyTime") : null;
        var item = new CloudServiceItem(id, name.Length == 0 ? "无标题笔记" : NotePreview(name, 80),
            modified, Description: summary)
        {
            IsProtected = HasRecordEnvelope(entry),
            Note = new CloudNoteMetadata(folderId, folderName, pinned, created)
        };
        var firstLine = title.Length == 0 && name.Length > 0 ? item.Name : null;
        _noteOwners.Add(item, new NoteOrigin(session, tag, OptionalNoteTime(entry, "modifyDate"), title, firstLine));
        return item;
    }

    private static DateTimeOffset? OptionalNoteTime(JsonElement source, string name)
    {
        if (!source.TryGetProperty(name, out var value) ||
            value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
            !long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) ||
            milliseconds <= 0 || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
    }

    private static string NotePreview(ReadOnlySpan<char> text, int limit)
    {
        if (text.Length <= limit) return text.ToString().ReplaceLineEndings(" ");
        if (char.IsHighSurrogate(text[limit - 1])) limit--;
        return text[..limit].ToString().ReplaceLineEndings(" ") + "…";
    }

    private static string NoteText(JsonElement entry, string value, CancellationToken token)
    {
        if (value.AsSpan().ContainsAny('<', '☺')) value = new NoteFormatter().Format(entry, value, token);
        // 实体只在排版完成后解码一次，正文写出的 &lt;img /&gt; 等仍是普通文字。
        return WebUtility.HtmlDecode(value);
    }

    private sealed partial class NoteFormatter(bool markdown = false)
    {
        private const RegexOptions Options =
            RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const string AttributePattern = """\s+[^\s<>"'=/]+\s*=\s*(?:"[^"]*"|'[^']*')""";
        private static readonly Regex Attribute = new(AttributePattern, Options);

        // 单字母样式仅识别小写，保留 List<I> 等泛型。最后一项处理摘要截在媒体属性中间的情况。
        private static readonly Regex Token = new($$"""
              \r\n? | \n
            | ☺[ \t]*(?<file>[^\s<>☺]+)(?<suffix><[^<>\r\n]*></>)?
            | <(?:new-format|0)\s*/>
            | <(?<style>/?(?:(?-i:b|i|u)|delete|background|size|mid-size|h3-size)) (?:{{AttributePattern}})* \s*/?>
            | <(?<tag>/?(?:text|quote|bullet|order|input|align|hr|br)) (?:{{AttributePattern}})* \s*/?>
            | <(?<tag>/?(?:img|sound|video)) (?:\s(?:[^<>"']|"[^"]*"|'[^']*')*)? /?>
            | <(?<tag>img|sound|video) [ \t]+ [^\r\n<]*
            """, Options | RegexOptions.IgnorePatternWhitespace);

        private readonly StringBuilder _text = new();
        // 缩进和计数共用固定层数，避免按外部提供的 indent 分配空间。
        private readonly long[] _numbers = new long[8];
        private int _quoteDepth;
        private bool _ordered;
        private bool _lineStarted;
        private bool _paragraphEnded;

        public string Format(JsonElement entry, string value, CancellationToken cancellationToken)
        {
            Dictionary<string, string>? attachments = null;
            var offset = 0;
            for (var token = Token.Match(value); token.Success; token = token.NextMatch())
            {
                cancellationToken.ThrowIfCancellationRequested();
                Append(value.AsSpan(offset, token.Index - offset));
                offset = token.Index + token.Length;
                if (token.ValueSpan[0] is '\r' or '\n') NewLine(token.ValueSpan);
                else if (token.Groups["file"] is { Success: true } file)
                {
                    attachments ??= AttachmentLabels(entry);
                    if (attachments.TryGetValue(file.Value, out var label))
                    {
                        if (label == CloudNoteImage.Marker) WriteImage(default, file.Value);
                        else Append(label);
                    }
                    else Append(token.Groups["suffix"].Success ? "[附件]" : token.ValueSpan);
                }
                else if (token.Groups["tag"] is { Success: true } tag)
                    WriteTag(tag.Value.ToLowerInvariant(), token.ValueSpan);
                else if (markdown && token.Groups["style"] is { Success: true } style)
                    WriteStyle(style.Value.ToLowerInvariant(), token.ValueSpan);
            }
            Append(value.AsSpan(offset));
            if (markdown) CloseStyles();
            cancellationToken.ThrowIfCancellationRequested();
            return _text.ToString();
        }

        private void NewLine(ReadOnlySpan<char> ending)
        {
            if (markdown) EndMarkdownLine();
            else _text.Append(ending);
            if (!_ordered) Array.Clear(_numbers);
            _ordered = _lineStarted = _paragraphEnded = false;
        }

        // 段尾延迟到下一段再补换行，已有的换行和显式空段落各保留一次。
        private void BeginLine(bool paragraph = false, bool list = false, bool divider = false)
        {
            if (_paragraphEnded || (paragraph && _lineStarted)) NewLine("\n");
            if (!_lineStarted && markdown) BeginMarkdownLine(list, divider);
            if (!_lineStarted && _quoteDepth > 0)
                _text.Append('>', markdown ? Math.Min(_quoteDepth, 8) : 1).Append(' ');
            _lineStarted = true;
        }

        // 返回实际文字起点。换行、引用前缀和 Markdown 转义都可能改变输出长度。
        private int Append(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty) return _text.Length;
            BeginLine();
            var start = _text.Length;
            if (markdown) EscapeMarkdown(_text, WebUtility.HtmlDecode(text.ToString()));
            else _text.Append(text);
            return start;
        }

        private void WriteTag(string name, ReadOnlySpan<char> tag)
        {
            switch (name)
            {
                case "quote" or "/quote":
                    _quoteDepth = Math.Max(0, _quoteDepth + (name == "quote" ? 1 : -1));
                    _paragraphEnded = _lineStarted;
                    break;
                case "align" or "/align" or "/text" or "/bullet" or "/order" or "/input":
                    _paragraphEnded = _lineStarted;
                    break;
                case "br": NewLine("\n"); break;
                case "img": WriteImage(tag); break;
                case "sound": Append("[音频]"); break;
                case "video": Append("[视频]"); break;
                case "hr":
                    BeginLine(paragraph: true, divider: true);
                    _text.Append("---");
                    _paragraphEnded = true;
                    break;
                case "text" or "bullet" or "order" or "input":
                    WriteParagraph(name, tag);
                    break;
            }
        }

        private void WriteParagraph(string name, ReadOnlySpan<char> tag)
        {
            if (name == "input" && !AttributeValue(tag, "type").Equals("checkbox", StringComparison.OrdinalIgnoreCase))
                return;
            BeginLine(paragraph: true, list: name != "text");
            var level = Math.Clamp(NumberAttribute(tag, "indent"), 1, _numbers.Length) - 1;
            _text.Append(' ', level * (markdown && name != "text" ? 4 : 2));
            if (name == "bullet") _text.Append("- ");
            if (name == "input")
                _text.Append(AttributeValue(tag, "checked").Equals("true", StringComparison.OrdinalIgnoreCase)
                    ? "- [x] " : "- [ ] ");
            if (name == "order")
            {
                // 0 或省略表示同层续号。回到上层后，下一组子项从 1 开始。
                _ordered = true;
                _numbers.AsSpan(level + 1).Clear();
                var number = NumberAttribute(tag, "inputNumber");
                _numbers[level] = number > 0 ? number : _numbers[level] + 1;
                _text.Append(_numbers[level]).Append(". ");
            }
        }

        private static int NumberAttribute(ReadOnlySpan<char> tag, string name) =>
            int.TryParse(AttributeValue(tag, name), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value : 0;

        private static ReadOnlySpan<char> AttributeValue(ReadOnlySpan<char> tag, string name)
        {
            foreach (var match in Attribute.EnumerateMatches(tag))
            {
                var pair = tag.Slice(match.Index, match.Length);
                var split = pair.IndexOf('=');
                if (pair[..split].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return pair[(split + 1)..].Trim()[1..^1];
            }
            return default;
        }

        // 旧笔记以 ☺ 后的标识关联附件。仅按清单匹配，保留正文里普通的笑脸。
        private static Dictionary<string, string> AttachmentLabels(JsonElement entry)
        {
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            entry.TryGetProperty("files", out var files);
            if (entry.TryGetProperty("setting", out var setting) && setting.ValueKind == JsonValueKind.Object &&
                setting.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                files = data;
            if (files.ValueKind != JsonValueKind.Array) return labels;
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object) continue;
                var id = AttachmentField(file, "rawId") ?? AttachmentField(file, "fileId") ??
                    AttachmentField(file, "digest");
                if (id == null) continue;
                labels[id] = AttachmentField(file, "mimeType") switch
                {
                    string mime when mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) => CloudNoteImage.Marker,
                    string mime when mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) => "[音频]",
                    string mime when mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) => "[视频]",
                    _ => "[附件]"
                };
            }
            return labels;

            static string? AttachmentField(JsonElement file, string name) =>
                file.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String &&
                field.GetString() is { Length: > 0 } text ? text : null;
        }
    }
}
