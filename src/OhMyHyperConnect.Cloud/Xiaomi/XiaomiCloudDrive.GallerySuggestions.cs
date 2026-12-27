// 独立实现。搜索建议与结果区块的字段参考 Guyuepp/xiaomi-drive-go 0dac45c（MIT，docs/gallery-notes.md §4.5–4.7）。
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudGallerySearch
{
    private const string GallerySuggestionLink = "https://gallery.i.mi.com/result?";
    private const string GalleryTagPlaceholder = "999999";
    private const int GallerySuggestionLimit = 128;

    // 查询对象只在本次授权内按候选原对象领取。界面既拿不到链接，也不能用标题构造查询。
    private readonly ConditionalWeakTable<XiaomiDriveSession, ConditionalWeakTable<CloudGallerySuggestion,
        GalleryParameters>> _gallerySuggestionQueries = new();

    private void LinkGallerySearchRenewal(XiaomiDriveSession expired, XiaomiDriveSession renewed)
    {
        // 恢复授权也可能触发续期，只有当前登录的原会话可以延续搜索。
        if (!ReferenceEquals(_session, expired) || expired.UserId != renewed.UserId) return;
        // 发布前关联同一张弱引用表，覆盖并发返回的首批候选。
        _gallerySuggestionQueries.Add(renewed, _gallerySuggestionQueries.GetOrCreateValue(expired));
    }

    private sealed record GalleryParameters(string Arguments, string? Tag, string? TagId, string? Accuracy)
    {
        public override string ToString() => nameof(GalleryParameters);
    }

    public Task<CloudGallerySuggestions> GetGallerySuggestionsAsync(string query, CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var keyword = query.Trim();
            if (keyword.Length is 0 or > CloudLibrary.GalleryQueryLimit || keyword.Any(char.IsControl))
                throw new CloudGallerySearchException($"请输入 1 至 {CloudLibrary.GalleryQueryLimit} 个字符的关键词。");

            var data = await ReadGallerySearchDataAsync(GallerySearchPath, "query=" + Uri.EscapeDataString(keyword), token)
                .ConfigureAwait(false);
            var session = _session ?? throw new CloudLoginRequiredException();
            var sources = _gallerySuggestionQueries.GetOrCreateValue(session);
            var suggestions = new List<CloudGallerySuggestion>();
            int restricted = 0, invalid = 0;
            foreach (var section in GallerySections(data))
            {
                token.ThrowIfCancellationRequested();
                if (section.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                var type = Required(section, "type");
                var end = type.AsSpan().IndexOfAny('_', '+');
                var category = (end < 0 ? type : type[..end]) switch
                {
                    "tag" => "分类",
                    "location" => "地点",
                    "time" => "时间",
                    "album" => "相册",
                    "people" => "人物",
                    _ => null
                };
                if (category == null || IsRemovedGalleryEntry(section)) continue;
                var items = Property(section, "items", JsonValueKind.Array);
                if (items.GetArrayLength() > GallerySuggestionLimit - suggestions.Count - restricted - invalid)
                    throw new CloudGallerySearchException("相册候选过多，请缩小搜索范围。");
                if (IsRestrictedGalleryEntry(section))
                {
                    restricted += items.GetArrayLength();
                    continue;
                }
                foreach (var item in items.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (item.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                    if (IsRemovedGalleryEntry(item)) continue;
                    if (IsRestrictedGalleryEntry(item) || category == "相册" && IsPrivateAlbum(Field(item, "id")))
                    {
                        restricted++;
                        continue;
                    }
                    try
                    {
                        var title = Property(item, "title", JsonValueKind.String).GetString()!.Trim();
                        if (title.Length is 0 or > 256 || title.Any(char.IsControl)) throw InvalidResponse();
                        var parameters = GalleryLinkParameters(Required(item, "url"), session.UserId);
                        if (parameters.TagId != null && category != "分类") throw InvalidResponse();
                        var count = Number(Field(item, "count") ?? "0");
                        var suggestion = new CloudGallerySuggestion(category, title, count > 0 ? count : null);
                        sources.Add(suggestion, parameters);
                        suggestions.Add(suggestion);
                    }
                    catch (InvalidDataException)
                    {
                        // 单个未知链接不影响同一页其他已核对的候选。
                        invalid++;
                    }
                }
            }
            return new CloudGallerySuggestions(suggestions.AsReadOnly(), restricted, invalid);
        }, cancellationToken);

    private static JsonElement.ArrayEnumerator GallerySections(JsonElement data)
    {
        var sections = Property(data, "sections", JsonValueKind.Array);
        if (sections.GetArrayLength() > GallerySuggestionLimit) throw InvalidResponse();
        return sections.EnumerateArray();
    }

    // 两种链接只提供字段，不作为请求目标。只解码一层，拒绝重复键、未知字段和覆盖账号的参数。
    private static GalleryParameters GalleryLinkParameters(string link, string userId,
        GalleryParameters? selected = null)
    {
        var list = selected != null;
        var prefix = list ? GalleryImageListPath + "?" : GallerySuggestionLink;
        if (link.Length > 8192 || !link.StartsWith(prefix, StringComparison.Ordinal) ||
            link.Contains('#') || link.Contains('\\') || link.Any(char.IsControl))
            throw InvalidResponse();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in link[prefix.Length..].Split('&', 16))
        {
            var split = part.IndexOf('=');
            if (split <= 0) throw InvalidResponse();
            var key = part[..split];
            var raw = part[(split + 1)..];
            for (var i = 0; i < raw.Length; i++)
            {
                if (raw[i] != '%') continue;
                if (!Uri.IsHexEncoding(raw, i)) throw InvalidResponse();
                i += 2;
            }
            var value = WebUtility.UrlDecode(raw);
            if (string.IsNullOrWhiteSpace(value) || value.Contains('\uFFFD') || value.Any(char.IsControl) ||
                !fields.TryAdd(key, value)) throw InvalidResponse();
            var valid = key switch
            {
                "type" => value == "imageList",
                "title" or "tag" => value.Length <= 256,
                "supportFeedback" => value == "true",
                "query" => IsGalleryQueryToken(value),
                "tagId" => value.Length <= 18 && value[0] != '0' && value.All(char.IsAsciiDigit),
                "userId" => value == userId,
                "clientVersion" => value == "a",
                "language" => value == "b",
                "accuracyMode" => list && value is ("high" or "low"),
                "pos" or "num" or "ts" => list && value.Length <= 19 && value.All(char.IsAsciiDigit),
                _ => false
            };
            if (!valid) throw InvalidResponse();
        }

        var tag = fields.GetValueOrDefault("tag");
        var tagId = fields.GetValueOrDefault("tagId");
        if (tagId == GalleryTagPlaceholder) tagId = selected?.TagId ?? throw InvalidResponse();
        if (selected != null && (tag != selected.Tag || tagId != selected.TagId)) throw InvalidResponse();
        string arguments;
        if (fields.TryGetValue("query", out var query))
        {
            if (tag != null || tagId != null) throw InvalidResponse();
            // 服务端的序列化查询仅按不透明字符串传递。
            arguments = "query=" + Uri.EscapeDataString(query);
        }
        else
        {
            if (tag == null || tagId == null) throw InvalidResponse();
            arguments = $"tag={Uri.EscapeDataString(tag)}&tagId={tagId}";
        }
        if (list || fields.ContainsKey("type")) arguments += "&type=imageList";
        if (fields.TryGetValue("title", out var title)) arguments += "&title=" + Uri.EscapeDataString(title);
        if (fields.ContainsKey("supportFeedback")) arguments += "&supportFeedback=true";
        return new GalleryParameters(arguments, tag, tagId, fields.GetValueOrDefault("accuracyMode"));
    }

    private static bool IsGalleryQueryToken(string value)
    {
        var text = value.TrimEnd('=');
        return text.Length is > 0 and <= 4096 && value.Length - text.Length <= 2 &&
            text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }
}
