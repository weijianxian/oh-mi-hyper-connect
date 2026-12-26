using System.Globalization;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>按稳定身份保留设备名称、同步偏好和上次选择。实时连接始终来自当前会话。</summary>
public sealed class DeviceCatalog
{
    private readonly Lock _gate = new();
    private readonly StringComparer _byName = StringComparer.Create(
        CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
    private RememberedDevice[] _online = [];

    public DeviceCatalog(DeviceCacheSnapshot? cache = null)
    {
        Snapshot = cache ?? new([], null);
        Update([]);
    }

    public DeviceCacheSnapshot Snapshot { get; private set; }
    public IReadOnlyList<RememberedDevice> Choices { get; private set; } = [];
    public RememberedDevice? Selected { get; private set; }

    public void Update(IReadOnlyList<TransferDevice> authenticated, string? selectedId = null)
    {
        lock (_gate)
        {
            // 在线设备可能多于缓存上限，刷新时从全部可选设备继承偏好。
            var previous = Choices.ToDictionary(device => device.StableId, StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow;
            _online = authenticated.GroupBy(device => device.StableId, StringComparer.Ordinal).Select(group =>
            {
                var known = previous.GetValueOrDefault(group.Key);
                var name = group.First().Name;
                // 同一设备可同时有多条认证连接。保留最新提示，时间相同时优先本次认证结果。
                var hint = group.Select(device => device.ReconnectHint).Append(known?.ReconnectHint)
                    .OfType<DeviceReconnectHint>().Where(item => item.VerifiedAt <= now).MaxBy(item => item.VerifiedAt);
                return known is null
                    ? new RememberedDevice(group.Key, name) { ReconnectHint = hint }
                    : known with { Name = name, ReconnectHint = hint };
            }).ToArray();
            Refresh(Snapshot.Devices, selectedId);
        }
    }

    public bool ForgetOffline(string stableId)
    {
        lock (_gate)
        {
            if (_online.Any(device => device.StableId == stableId) ||
                !Snapshot.Devices.Any(device => device.StableId == stableId)) return false;

            Refresh(Snapshot.Devices.Where(device => device.StableId != stableId));
            return true;
        }
    }

    public void SetClipboardEnabled(string stableId, bool enabled) =>
        UpdatePreference(stableId, device => device with { ClipboardEnabled = enabled });

    public void SetLocalRingEnabled(string stableId, bool enabled) =>
        UpdatePreference(stableId, device => device with { LocalRingEnabled = enabled });

    public void SetPreferredRecipient(string stableId, bool enabled) =>
        UpdatePreference(stableId, device => device with { PreferredRecipient = enabled });

    public void SetScreenPlacement(string stableId, ScreenWindowPlacement placement) =>
        UpdatePreference(stableId, device => device with { ScreenPlacement = placement });

    public void SetClipboardFormats(string stableId, ClipboardOptions formats) =>
        UpdatePreference(stableId, device => device with { ClipboardFormats = formats });

    public void SetNotifications(string stableId, bool enabled, IReadOnlyList<string> packages)
    {
        var selection = NotificationApps.CopyValid(packages);
        if (enabled && selection is null) return;
        UpdatePreference(stableId, device => device with
        {
            // 关闭不依赖编辑中的应用列表，仍记住最后一次有效选择。
            NotificationsEnabled = enabled,
            NotificationPackages = selection ?? device.NotificationPackages
        });
    }

    private void UpdatePreference(string stableId, Func<RememberedDevice, RememberedDevice> update)
    {
        lock (_gate)
        {
            var device = Choices.FirstOrDefault(item => item.StableId == stableId);
            if (device is null) return;
            var updated = update(device);
            if (updated == device) return;
            RememberedDevice Replace(RememberedDevice item) => item.StableId == stableId ? updated : item;
            _online = _online.Select(Replace).ToArray();
            Refresh(Snapshot.Devices.Select(Replace));
        }
    }

    private void Refresh(IEnumerable<RememberedDevice> cached, string? selectedId = null)
    {
        // 先合并在线名称。发现顺序、设备改名和 IP 变化都不应切换用户的目标。
        var recent = _online.UnionBy(cached, device => device.StableId, StringComparer.Ordinal).ToArray();
        var preferred = selectedId ?? Snapshot.SelectedId;
        Selected = recent.FirstOrDefault(device => device.StableId == preferred) ?? recent.FirstOrDefault();

        // 选中项始终排第一。超限时从末尾优先淘汰没有常用、同步或查找偏好的设备。
        var saved = recent.OrderByDescending(device => device == Selected).ToArray();
        if (saved.Length > DeviceCacheSnapshot.MaxDevices)
        {
            var evicted = saved.Skip(1).Reverse()
                .OrderBy(device => device.PreferredRecipient || device.ClipboardEnabled ||
                    device.NotificationsEnabled || device.LocalRingEnabled)
                .Take(saved.Length - DeviceCacheSnapshot.MaxDevices).ToHashSet();
            saved = saved.Where(device => !evicted.Contains(device)).ToArray();
        }
        if (Selected?.StableId != Snapshot.SelectedId || !Snapshot.Devices.SequenceEqual(saved))
            Snapshot = new(Array.AsReadOnly(saved), Selected?.StableId);

        // 离线设备被淘汰后，下次选择时已无法从快照中找到它，应同步移出菜单。
        Choices = _online.UnionBy(saved, device => device.StableId, StringComparer.Ordinal)
            .OrderBy(device => device.Name, _byName)
            .ThenBy(device => device.StableId, StringComparer.Ordinal).ToArray();
    }
}
