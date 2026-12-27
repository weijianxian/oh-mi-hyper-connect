using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private async Task<JsonElement> ReadServiceDataAsync(string path, CancellationToken token,
        bool allowRecordEnvelope = false)
    {
        var data = await ReadServiceResponseAsync(path, token).ConfigureAwait(false);
        CheckServiceAccess(data, allowRecordEnvelope: allowRecordEnvelope);
        return data;
    }

    // 各云服务可独立拒绝访问。只有复核云盘根目录后发生了续期，才重试一次当前只读请求。
    // 返回后须按服务核对条目权限。相册的普通存储响应可以只指示原件需要分块读取。
    private async Task<JsonElement> ReadServiceResponseAsync(string path, CancellationToken token)
    {
        var session = _session ?? throw new CloudLoginRequiredException();
        try
        {
            return await CloudDataAsync(path, session, token, isItem: true).ConfigureAwait(false);
        }
        catch (Exception error) when (error is CloudLoginRequiredException or CloudItemAccessException)
        {
            var root = await ReadAsync(ChildrenPath("0", 1, 1), token, isItem: false).ConfigureAwait(false);
            _ = Records(root, isRoot: true);
            var renewed = _session ?? throw new CloudLoginRequiredException();
            if (ReferenceEquals(session, renewed)) throw new CloudItemAccessException();
            try
            {
                return await CloudDataAsync(path, renewed, token, isItem: true).ConfigureAwait(false);
            }
            catch (CloudLoginRequiredException)
            {
                throw new CloudItemAccessException();
            }
        }
    }

    private bool CheckServiceAccess(JsonElement data, bool skipRestricted = false, bool allowRecordEnvelope = false)
    {
        if (!CheckServiceVisibility(data, skipRestricted)) return false;
        if ((IsProtectionEnabled(data, false) || HasProtectionInfo(data, false)) &&
            !(allowRecordEnvelope && HasRecordEnvelope(data)))
            return skipRestricted ? false : throw new CloudEncryptionException();
        return true;
    }

    private bool CheckServiceVisibility(JsonElement data, bool skipRestricted)
    {
        if (data.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        if (IsRemoved(data)) throw new InvalidDataException("云端条目已删除，请刷新后重试。");
        if (IsPrivateServiceEntry(data))
            return skipRestricted ? false : throw new CloudItemAccessException();
        VerifyServiceOwner(data);
        // 内层 storage 的访问限制独立生效，顶层的加密标记和信封不能覆盖它。
        if (data.TryGetProperty("storage", out var storage) && storage.ValueKind != JsonValueKind.Null)
        {
            if (storage.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            VerifyServiceOwner(storage);
            if (IsRemoved(storage) || IsPrivateServiceEntry(storage))
                return skipRestricted ? false : throw new CloudItemAccessException();
            if (IsProtected(storage))
                return skipRestricted ? false : throw new CloudEncryptionException();
        }
        return true;
    }

    private void VerifyServiceOwner(JsonElement data)
    {
        var current = _session?.UserId ?? throw new CloudLoginRequiredException();
        if (Field(data, "userId") is { } user && user != current ||
            Field(data, "ownerId") is { } owner && owner != current)
            throw InvalidResponse();
    }

    private static bool IsPrivateServiceEntry(JsonElement data) =>
        IsPrivate(data) || Field(data, "status")?.ToLowerInvariant() is "private" or "secret" ||
        Field(data, "type")?.ToLowerInvariant() is "private" or "secret" ||
        Field(data, "note_content_type")?.ToLowerInvariant() is "private" or "secret" ||
        PrivateFlag(data, "isPrivate") || PrivateFlag(data, "private") ||
        PrivateFlag(data, "isSecret") || PrivateFlag(data, "secret") ||
        PrivateFlag(data, "isHidden") || PrivateFlag(data, "hidden");

    private static bool PrivateFlag(JsonElement data, string name)
    {
        if (!data.TryGetProperty(name, out var flag)) return false;
        return flag.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.False => false,
            JsonValueKind.Number => flag.GetRawText() != "0",
            JsonValueKind.String => !flag.ValueEquals("0") && !flag.ValueEquals("false"),
            _ => true
        };
    }

    private static DateTimeOffset? ServiceTime(JsonElement entry, params ReadOnlySpan<string> fields)
    {
        foreach (var field in fields)
        {
            var value = Number(Field(entry, field) ?? "0");
            if (value > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) throw InvalidResponse();
            if (value > 0) return DateTimeOffset.FromUnixTimeMilliseconds(value);
        }
        return null;
    }
}
