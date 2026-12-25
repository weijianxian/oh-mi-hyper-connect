using System.Globalization;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>保留上次选择的设备。缓存只能提供名称，实时连接始终来自当前会话。</summary>
public sealed class DeviceCatalog
{
    private readonly StringComparer _byName = StringComparer.Create(
        CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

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
        // 先合并在线名称。发现顺序、设备改名和 IP 变化都不应切换用户的目标。
        var online = authenticated.Select(device => new RememberedDevice(device.StableId, device.Name))
            .ToArray();
        var recent = online.UnionBy(Snapshot.Devices, device => device.StableId, StringComparer.Ordinal).ToArray();
        var preferred = selectedId ?? Snapshot.SelectedId;
        Selected = recent.FirstOrDefault(device => device.StableId == preferred) ?? recent.FirstOrDefault();

        // 上限只约束持久化列表。即使在线设备超过上限，也总是保留当前设备。
        var saved = recent.OrderByDescending(device => device == Selected)
            .Take(DeviceCacheSnapshot.MaxDevices).ToArray();
        if (Selected?.StableId != Snapshot.SelectedId || !Snapshot.Devices.SequenceEqual(saved))
            Snapshot = new(saved, Selected?.StableId);

        // 离线设备被淘汰后，下次选择时已无法从快照中找到它，应同步移出菜单。
        Choices = online.UnionBy(saved, device => device.StableId, StringComparer.Ordinal)
            .OrderBy(device => device.Name, _byName)
            .ThenBy(device => device.StableId, StringComparer.Ordinal).ToArray();
    }
}
