using System.Net;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static partial class XiaomiLyraDiscovery
{
    private static readonly TimeSpan HintLifetime = TimeSpan.FromHours(24);

    internal static IReadOnlyList<TransferDevice> Candidates(IReadOnlyList<XiaomiLyraEndpoint> discovered,
        IReadOnlyList<RememberedDevice> remembered, string? adapterId)
    {
        var candidates = discovered.Select(item =>
            new TransferDevice($"{item.Ip}:{item.Port}", item.Name.Trim())).ToList();
        if (remembered.Count == 0) return candidates;

        var network = new LocalNetwork(adapterId);
        candidates.AddRange(ReconnectCandidates(discovered, remembered, DateTimeOffset.UtcNow,
            (peer, verifiedAt) => network.RouteFor(peer.Address)?.ToHint(peer, verifiedAt)));
        return candidates;
    }

    internal static IEnumerable<TransferDevice> ReconnectCandidates(IReadOnlyList<XiaomiLyraEndpoint> discovered,
        IReadOnlyList<RememberedDevice> remembered, DateTimeOffset now,
        Func<IPEndPoint, DateTimeOffset, DeviceReconnectHint?> routeFor)
    {
        // 新广播可能使用不同的动态端口，同一地址只用本轮结果。历史地址冲突时优先最近的认证。
        var addresses = discovered.Select(item => item.Ip).ToHashSet(StringComparer.Ordinal);
        foreach (var known in remembered.OrderByDescending(item => item.ReconnectHint?.VerifiedAt))
        {
            if (known.ReconnectHint is not { } hint || addresses.Contains(hint.Address) ||
                !TryGetEndpoint(hint, now, out var peer) ||
                routeFor(peer, hint.VerifiedAt) != hint) continue;
            addresses.Add(hint.Address);
            yield return new TransferDevice(peer.ToString(), known.Name)
            {
                StableId = known.StableId,
                ReconnectHint = hint
            };
        }
    }

    internal static bool TryGetEndpoint(DeviceReconnectHint hint, DateTimeOffset now, out IPEndPoint peer)
    {
        peer = null!;
        if (hint.VerifiedAt > now || now - hint.VerifiedAt >= HintLifetime ||
            hint.Port is < 1 or > ushort.MaxValue || string.IsNullOrWhiteSpace(hint.AdapterId) ||
            hint.PrefixLength is < 1 or > 31 || !IPAddress.TryParse(hint.Address, out var address) ||
            !IsPrivate(address) || address.ToString() != hint.Address) return false;
        peer = new IPEndPoint(address, hint.Port);
        return true;
    }

    // 发现之后仍可能切换网卡。发送物理握手之前再核对网卡、本机地址、前缀、网关和目标。
    internal static (IPAddress Source, DeviceReconnectHint? Route, bool HasWireless) ResolveRoute(
        IPEndPoint peer, string? adapterId, DeviceReconnectHint? expected)
    {
        if (expected != null && (!TryGetEndpoint(expected, DateTimeOffset.UtcNow, out var saved) ||
            !saved.Equals(peer))) throw new LanAdapterException("上次的设备地址已失效，请重新发现设备。");
        if (adapterId == null && IPAddress.IsLoopback(peer.Address)) return (IPAddress.Loopback, null, false);
        var network = new LocalNetwork(adapterId);
        var local = network.RouteFor(peer.Address)
            ?? throw new LanAdapterException("当前网卡无法连接设备，请检查局域网和网卡设置后刷新。");
        var route = local.ToHint(peer, expected?.VerifiedAt ?? DateTimeOffset.UtcNow);
        if (expected != null && route != expected)
            throw new LanAdapterException("局域网连接已变化，请重新发现设备。");
        return (local.Address, route, network.HasWireless);
    }
}
