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
    public Task<CloudServicePage> ListNotesAsync(string? page, CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var path = FormattableString.Invariant($"/note/full/page/?limit=50&ts={now}");
            if (!string.IsNullOrEmpty(page))
                path += "&syncTag=" + Uri.EscapeDataString(CheckedNoteTag(page));
            var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
            var next = NextNoteTag(data, page);
            // 文件夹与笔记分开返回，仅有文件夹的页也可能带有下一页游标。
            if (!data.TryGetProperty("entries", out var entries))
                return new CloudServicePage([], next);
            if (entries.ValueKind != JsonValueKind.Array) throw InvalidResponse();

            var items = new List<CloudServiceItem>();
            var protectedCount = 0;
            var requiresVerification = false;
            var hasIntegrityFailure = false;
            foreach (var entry in entries.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (entry.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                if (IsRemoved(entry) || IsNoteFolder(entry)) continue;
                if (!CheckNoteAccess(entry, out var extra, skipRestricted: true))
                {
                    protectedCount++;
                    continue;
                }
                try
                {
                    items.Add(ParseNoteItem(entry, extra));
                }
                catch (CloudVerificationRequiredException)
                {
                    protectedCount++;
                    requiresVerification = true;
                }
                catch (CloudContentIntegrityException)
                {
                    protectedCount++;
                    hasIntegrityFailure = true;
                }
            }
            return new CloudServicePage(items, next, protectedCount)
            {
                RequiresVerification = requiresVerification,
                HasIntegrityFailure = hasIntegrityFailure
            };
        }, cancellationToken);

    public Task<string> ReadNoteAsync(CloudServiceItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        return ExecuteAsync(async token =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var path = FormattableString.Invariant($"/note/note/{CheckedId(item.Id)}/?ts={now}");
            var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
            var entry = Property(data, "entry", JsonValueKind.Object);
            CheckNoteAccess(entry, out _);
            if (Required(entry, "id") != item.Id || IsNoteFolder(entry))
                throw new InvalidDataException("云端笔记已变更，请刷新后重试。");
            if (item.IsProtected && !HasRecordEnvelope(entry))
                throw new CloudEncryptionException(isUnconfirmed: true);
            return NoteText(entry, ReadNoteContent(entry, preview: false));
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

    private bool CheckNoteAccess(JsonElement entry, out JsonElement extra, bool skipRestricted = false)
    {
        extra = default;
        if (!CheckServiceAccess(entry, skipRestricted, allowRecordEnvelope: true)) return false;
        // 小米笔记的私密文件夹固定为 2，接口可能返回数字或字符串。
        if (Field(entry, "folderId")?.Trim().TrimStart('0') == "2")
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

    private CloudServiceItem ParseNoteItem(JsonElement entry, JsonElement extra)
    {
        var id = CheckedId(Required(entry, "id"));
        var title = extra.ValueKind == JsonValueKind.Object ? Field(extra, "title") : null;
        if (string.IsNullOrWhiteSpace(title)) title = Field(entry, "subject");
        var text = NoteText(entry, ReadNoteContent(entry, preview: true)).Trim();
        var name = NoteText(entry, title ?? "").Trim();
        if (name.Length == 0)
        {
            var end = text.IndexOfAny(['\r', '\n']);
            name = end < 0 ? text : text[..end];
            text = end < 0 ? "" : text[end..].TrimStart();
        }
        var summary = text.Length == 0 || text == name ? null : NotePreview(text, 120);
        return new CloudServiceItem(id, name.Length == 0 ? "无标题笔记" : NotePreview(name, 80),
            ServiceTime(entry, "modifyDate", "createDate"), Description: summary)
            { IsProtected = HasRecordEnvelope(entry) };
    }

    private static string NotePreview(string text, int limit)
    {
        if (text.Length <= limit) return text.ReplaceLineEndings(" ");
        if (char.IsHighSurrogate(text[limit - 1])) limit--;
        return text[..limit].ReplaceLineEndings(" ") + "…";
    }

    private static string NoteText(JsonElement entry, string value)
    {
        if (value.AsSpan().ContainsAny('<', '☺')) value = new NoteFormatter().Format(entry, value);
        // 实体只在排版完成后解码一次，正文写出的 &lt;img /&gt; 等仍是普通文字。
        return WebUtility.HtmlDecode(value);
    }

    private sealed class NoteFormatter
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
            | </?(?:(?-i:b|i|u)|delete|background|size|mid-size|h3-size) (?:{{AttributePattern}})* \s*/?>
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

        public string Format(JsonElement entry, string value)
        {
            Dictionary<string, string>? attachments = null;
            var offset = 0;
            for (var token = Token.Match(value); token.Success; token = token.NextMatch())
            {
                Append(value.AsSpan(offset, token.Index - offset));
                offset = token.Index + token.Length;
                if (token.ValueSpan[0] is '\r' or '\n') NewLine(token.ValueSpan);
                else if (token.Groups["file"] is { Success: true } file)
                {
                    attachments ??= AttachmentLabels(entry);
                    if (attachments.TryGetValue(file.Value, out var label)) Append(label);
                    else Append(token.Groups["suffix"].Success ? "[附件]" : token.ValueSpan);
                }
                else if (token.Groups["tag"] is { Success: true } tag)
                    WriteTag(tag.Value.ToLowerInvariant(), token.ValueSpan);
            }
            Append(value.AsSpan(offset));
            return _text.ToString();
        }

        private void NewLine(ReadOnlySpan<char> ending)
        {
            _text.Append(ending);
            if (!_ordered) Array.Clear(_numbers);
            _ordered = _lineStarted = _paragraphEnded = false;
        }

        // 段尾延迟到下一段再补换行，已有的换行和显式空段落各保留一次。
        private void BeginLine(bool paragraph = false)
        {
            if (_paragraphEnded || (paragraph && _lineStarted)) NewLine("\n");
            if (!_lineStarted && _quoteDepth > 0) _text.Append("> ");
            _lineStarted = true;
        }

        private void Append(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty) return;
            BeginLine();
            _text.Append(text);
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
                case "img": Append("[图片]"); break;
                case "sound": Append("[音频]"); break;
                case "video": Append("[视频]"); break;
                case "hr":
                    BeginLine(paragraph: true);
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
            BeginLine(paragraph: true);
            var level = Math.Clamp(NumberAttribute(tag, "indent"), 1, _numbers.Length) - 1;
            _text.Append(' ', level * 2);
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
                    string mime when mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) => "[图片]",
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
