// 容量字段参考 xiaomi-drive-go 的 docs/api-notes.md §4.1 和 micloud-cli 的 commands/account.ts。
using System.Globalization;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudQuota
{
    private const int MaxQuotaDetails = 64;

    public Task<CloudQuota> GetQuotaAsync(CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var path = FormattableString.Invariant($"/status/alldetail?ts={timestamp}");
            var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
            var total = Number(Required(data, "totalQuota"));
            var used = Number(Required(data, "used"));
            if (!data.TryGetProperty("usedDetail", out var detail) || detail.ValueKind != JsonValueKind.Object)
                return new CloudQuota(total, used);

            var drive = detail.TryGetProperty("Drive", out var usage) ? QuotaBytes(usage) : null;
            var items = new List<CloudQuotaDetail>();
            var hasMore = false;
            foreach (var category in detail.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                var bytes = category.NameEquals("Drive") ? drive : QuotaBytes(category.Value);
                if (bytes == null || QuotaLabel(category) is not { } name) continue;
                if (items.Count == MaxQuotaDetails)
                {
                    hasMore = true;
                    break;
                }
                items.Add(new CloudQuotaDetail(name, bytes.Value));
            }
            return new CloudQuota(total, used, drive) { Details = items.AsReadOnly(), HasMoreDetails = hasMore };
        }, cancellationToken);

    // 兼容旧版直接提供字节数的分项。缺失或无效的可选值不按 0 字节展示。
    private static long? QuotaBytes(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (!value.TryGetProperty("size", out var size)) return null;
            value = size;
        }
        var text = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            _ => null
        };
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
    }

    private static string? QuotaLabel(JsonProperty category)
    {
        if (category.Value.ValueKind == JsonValueKind.Object && category.Value.TryGetProperty("text", out var text) &&
            text.ValueKind == JsonValueKind.String && Clean(text.GetString()) is { } label)
            return label;
        return category.Name switch
        {
            "Drive" => "云盘",
            "GalleryImage" => "相册图片",
            "GalleryVideo" => "相册视频",
            "Recorder" => "录音",
            "NoteSize" => "笔记",
            var key => Clean(key)
        };

        static string? Clean(string? value) =>
            value?.Trim() is { Length: > 0 and <= 64 } name &&
            !name.Any(c => char.IsControl(c) || c is >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069')
                ? name : null;
    }
}
