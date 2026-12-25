using System.Globalization;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>按稳定身份保留设备名称、剪贴板偏好和上次选择。实时连接始终来自当前会话。</summary>
public sealed class DeviceCatalog
{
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
        // 在线设备可能多于缓存上限，刷新时从全部可选设备继承偏好。
        var clipboard = Choices.ToDictionary(device => device.StableId, device => device.ClipboardEnabled,
            StringComparer.Ordinal);
        _online = authenticated.Select(device => new RememberedDevice(
            device.StableId, device.Name, clipboard.GetValueOrDefault(device.StableId))).ToArray();
        Refresh(Snapshot.Devices, selectedId);
    }

    public void SetClipboardEnabled(string stableId, bool enabled)
    {
        var device = Choices.FirstOrDefault(item => item.StableId == stableId);
        if (device is null || device.ClipboardEnabled == enabled)
            return;

        var updated = device with { ClipboardEnabled = enabled };
        RememberedDevice Replace(RememberedDevice item) => item.StableId == stableId ? updated : item;
        _online = _online.Select(Replace).ToArray();
        Refresh(Snapshot.Devices.Select(Replace));
    }

    private void Refresh(IEnumerable<RememberedDevice> cached, string? selectedId = null)
    {
        // 先合并在线名称。发现顺序、设备改名和 IP 变化都不应切换用户的目标。
        var recent = _online.UnionBy(cached, device => device.StableId, StringComparer.Ordinal).ToArray();
        var preferred = selectedId ?? Snapshot.SelectedId;
        Selected = recent.FirstOrDefault(device => device.StableId == preferred) ?? recent.FirstOrDefault();

        // 选中项始终排第一。超限时从末尾优先淘汰未开启剪贴板的设备，保留其余设备的顺序。
        var saved = recent.OrderByDescending(device => device == Selected).ToArray();
        if (saved.Length > DeviceCacheSnapshot.MaxDevices)
        {
            var evicted = saved.Skip(1).Reverse().OrderBy(device => device.ClipboardEnabled)
                .Take(saved.Length - DeviceCacheSnapshot.MaxDevices).ToHashSet();
            saved = saved.Where(device => !evicted.Contains(device)).ToArray();
        }
        if (Selected?.StableId != Snapshot.SelectedId || !Snapshot.Devices.SequenceEqual(saved))
            Snapshot = new(saved, Selected?.StableId);

        // 离线设备被淘汰后，下次选择时已无法从快照中找到它，应同步移出菜单。
        Choices = _online.UnionBy(saved, device => device.StableId, StringComparer.Ordinal)
            .OrderBy(device => device.Name, _byName)
            .ThenBy(device => device.StableId, StringComparer.Ordinal).ToArray();
    }
}
