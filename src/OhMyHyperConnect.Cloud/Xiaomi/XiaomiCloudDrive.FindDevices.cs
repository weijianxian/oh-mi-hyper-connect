// 独立实现。查找设备的只读接口与组件字段参考 xiaomi-interconnect da220f1 的 micloud/client/find.rs。
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudFindDevices
{
    // 两层都按对象引用匹配。换票或重新登录后，旧列表不能用新凭据查询，界面也拿不到 fid。
    private readonly ConditionalWeakTable<XiaomiDriveSession, ConditionalWeakTable<CloudFindDevice, string>>
        _findDeviceIds = new();

    public Task<CloudFindDeviceList> ListFindDevicesAsync(CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var user = _session?.UserId ?? throw new CloudLoginRequiredException();
            var devices = new Dictionary<string, CloudFindDevice>(StringComparer.Ordinal);
            var excluded = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            var remaining = 1000;
            var restricted = 0;
            var invalid = 0;
            string? cursor = null;
            for (var page = 1; ; ++page)
            {
                token.ThrowIfCancellationRequested();
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var path = FormattableString.Invariant($"/find/v2/apple/device/status/list?ts={now}");
                if (cursor != null) path += "&token=" + Uri.EscapeDataString(cursor);
                var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
                var rows = Property(data, "deviceList", JsonValueKind.Array);
                remaining -= rows.GetArrayLength();
                if (remaining < 0) throw IncompleteList();
                foreach (var row in rows.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    string? fid = null;
                    try
                    {
                        if (row.ValueKind != JsonValueKind.Object) throw InvalidResponse();
                        // 共享设备与当前账号可能同时出现在清单中。
                        if (Required(row, "userId") != user) continue;
                        var id = Required(row, "fid");
                        if (id.Length > 512 || string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl))
                            throw InvalidResponse();
                        if (excluded.Contains(id)) continue;
                        fid = id;
                        var removed = IsRemoved(row);
                        if (removed || !CheckServiceAccess(row, skipRestricted: true))
                        {
                            devices.Remove(fid);
                            excluded.Add(fid);
                            if (!removed) restricted++;
                            continue;
                        }
                        devices[fid] = ParseFindDevice(row, "未命名设备", token);
                    }
                    catch (InvalidDataException)
                    {
                        if (fid != null)
                        {
                            devices.Remove(fid);
                            excluded.Add(fid);
                        }
                        invalid++;
                    }
                }

                if (!data.TryGetProperty("hasMore", out _))
                {
                    if (Field(data, "nextToken") is { Length: > 0 }) throw IncompleteList();
                    break;
                }
                if (!HasMore(data, 0, null)) break;
                if (page == 10 || remaining == 0) throw IncompleteList();
                cursor = Property(data, "nextToken", JsonValueKind.String).GetString();
                if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 4096 || cursor.Any(char.IsControl) ||
                    !cursors.Add(cursor)) throw IncompleteList();
            }

            token.ThrowIfCancellationRequested();
            var session = _session ?? throw new CloudLoginRequiredException();
            if (session.UserId != user) throw new CloudItemAccessException();
            var ids = _findDeviceIds.GetOrCreateValue(session);
            foreach (var (fid, device) in devices) ids.Add(device, fid);
            var comparer = StringComparer.Create(CultureInfo.CurrentCulture,
                CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
            var items = devices.Values.OrderBy(device => device.Name, comparer).ToArray();
            return new CloudFindDeviceList(Array.AsReadOnly(items), restricted, invalid);
        }, cancellationToken);

    public Task<CloudFindDevice> GetFindDeviceStatusAsync(CloudFindDevice device, CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var session = _session ?? throw new CloudLoginRequiredException();
            if (!_findDeviceIds.TryGetValue(session, out var ids) || !ids.TryGetValue(device, out var fid))
                throw new CloudItemAccessException();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var path = FormattableString.Invariant(
                $"/find/v3/device/status?ts={now}&targetUserId={session.UserId}&targetFid={Uri.EscapeDataString(fid)}&syncMode=0");
            var data = await ReadServiceDataAsync(path, token).ConfigureAwait(false);
            if (Required(data, "userId") != session.UserId || Required(data, "fid") != fid)
                throw new CloudItemAccessException();
            var result = ParseFindDevice(data, device.Name, token);
            token.ThrowIfCancellationRequested();
            _findDeviceIds.GetOrCreateValue(_session ?? throw new CloudLoginRequiredException()).Add(result, fid);
            return result;
        }, cancellationToken);

    private CloudFindDevice ParseFindDevice(JsonElement row, string fallback, CancellationToken token)
    {
        var name = FindDeviceName(row) ?? fallback;
        if (!row.TryGetProperty("componentList", out var components) || components.ValueKind == JsonValueKind.Null)
            return new CloudFindDevice(name, null, null);
        if (components.ValueKind != JsonValueKind.Array) throw InvalidResponse();
        var anyOnline = false;
        var allOffline = components.GetArrayLength() > 0;
        CloudFindBattery? battery = null;
        foreach (var component in components.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (component.ValueKind != JsonValueKind.Object ||
                !component.TryGetProperty("componentId", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt32(out var number) || number < 0 || IsRemoved(component) ||
                !CheckServiceAccess(component, skipRestricted: true))
            {
                allOffline = false;
                continue;
            }
            var online = FindBoolean(component, "online");
            anyOnline |= online == true;
            allOffline &= online == false;
            if (!component.TryGetProperty("batteryInfo", out var info) || info.ValueKind != JsonValueKind.Object ||
                IsRemoved(info) || !CheckServiceAccess(info, skipRestricted: true) ||
                !info.TryGetProperty("level", out var level) || level.ValueKind != JsonValueKind.Number ||
                !level.TryGetInt32(out var percent) || percent is < 0 or > 100) continue;

            DateTimeOffset? reported = null;
            if (info.TryGetProperty("clientUpdateTime", out var time) && time.ValueKind == JsonValueKind.Number &&
                time.TryGetInt64(out var ms) && ms > 0 && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                reported = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            if (battery == null || Nullable.Compare(reported, battery.ReportedAt) >= 0)
                battery = new CloudFindBattery(percent, FindBoolean(info, "charging"), reported);
        }
        return new CloudFindDevice(name, anyOnline ? true : allOffline ? false : null, battery);
    }

    private static bool? FindBoolean(JsonElement entry, string field) =>
        entry.TryGetProperty(field, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;

    private static string? FindDeviceName(JsonElement row)
    {
        if (!row.TryGetProperty("componentModelInfo", out var info) || info.ValueKind != JsonValueKind.Object ||
            !info.TryGetProperty("0", out var primary) || primary.ValueKind != JsonValueKind.Object ||
            !primary.TryGetProperty("modelName", out var names) || names.ValueKind != JsonValueKind.Object)
            return null;
        if (names.TryGetProperty("zhCN", out var chinese) && ReadName(chinese) is { } name) return name;
        if (names.TryGetProperty("defaultName", out var fallback) && ReadName(fallback) is { } other) return other;
        foreach (var field in names.EnumerateObject())
            if (ReadName(field.Value) is { } localized) return localized;
        return null;

        static string? ReadName(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString()?.Trim() is not { Length: > 0 and <= 4096 } raw)
                return null;
            if (raw[0] is '[' or '"') return null;
            if (raw[0] != '{') return Clean(raw);
            try
            {
                var model = JsonElement.Parse(raw, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
                return Label(model, "deviceName") ?? Label(model, "modelName");
            }
            catch (JsonException) { return null; }
        }

        static string? Label(JsonElement model, string property) =>
            model.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? Clean(value.GetString()) : null;

        static string? Clean(string? text) =>
            text?.Trim() is { Length: > 0 and <= 256 } label && !label.Any(char.IsControl) ? label : null;
    }
}
