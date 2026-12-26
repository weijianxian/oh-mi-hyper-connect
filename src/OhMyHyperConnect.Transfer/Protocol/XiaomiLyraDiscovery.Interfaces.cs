using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static partial class XiaomiLyraDiscovery
{
    internal const string AdapterUnavailable = "所选网卡不可用，请重新连接后刷新，或在设置中改为自动选择。";

    internal static IReadOnlyList<LanAdapter> GetLanAdapters() => new LocalNetwork(null).Adapters();

    internal static IPAddress? FindLocalIp(IPAddress peer, string? adapterId = null)
    {
        if (peer.AddressFamily != AddressFamily.InterNetwork) return null;
        if (IPAddress.IsLoopback(peer)) return adapterId == null ? IPAddress.Loopback : null;
        return new LocalNetwork(adapterId).SourceFor(peer);
    }

    // 子通道可晚于主连接很久才建立。路由变化后只能重新认证，禁止改用其他出站地址。
    internal static void VerifyRoute(IPAddress localIp, IPAddress peerIp)
    {
        if (!localIp.Equals(FindLocalIp(peerIp)))
            throw new LanAdapterException("局域网连接已变化，请检查网卡设置并重新连接设备。");
    }

    // 只查询 Windows 为目的地址选定的接口。显式选择只能缩小范围，不能覆盖系统路由。
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetBestInterface(uint destination, out uint index);

    private sealed class LocalNetwork
    {
        private readonly HashSet<IPAddress> _ownAddresses = [];
        private readonly List<LocalAddress> _addresses = [];
        internal HashSet<string> InterfaceIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal bool HasWireless { get; }

        internal LocalNetwork(string? adapterId)
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || !nic.Supports(NetworkInterfaceComponent.IPv4))
                    continue;
                try
                {
                    var properties = nic.GetIPProperties();
                    foreach (var item in properties.UnicastAddresses)
                        if (item.Address.AddressFamily == AddressFamily.InterNetwork) _ownAddresses.Add(item.Address);

                    // 即使当前认证路由经过有线网卡，物理握手也要报告本机可用的无线能力。
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                        !IsVirtual(nic.Name, nic.Description)) HasWireless = true;
                    if (adapterId != null && !string.Equals(nic.Id, adapterId, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or
                        NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.FastEthernetFx or
                        NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.GigabitEthernet or
                        NetworkInterfaceType.Wireless80211) ||
                        !nic.SupportsMulticast || IsVirtual(nic.Name, nic.Description) ||
                        properties.GetIPv4Properties() is not { Index: > 0 } ipv4)
                        continue;
                    var gateway = properties.GatewayAddresses.Select(entry => entry.Address)
                        .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork);
                    foreach (var item in properties.UnicastAddresses)
                    {
                        if (!IsPrivate(item.Address) || item.PrefixLength is < 1 or > 31 ||
                            item.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred)
                            continue;
                        InterfaceIds.Add(nic.Id);
                        _addresses.Add(new(nic.Id, nic.Name, ipv4.Index, item.Address, item.PrefixLength,
                            gateway?.ToString() ?? ""));
                    }
                }
                catch (NetworkInformationException)
                {
                    // 枚举期间拔出或禁用的网卡留待下一轮刷新。
                }
            }
            if (adapterId != null && InterfaceIds.Count == 0)
                throw new LanAdapterException(AdapterUnavailable);
        }

        internal IReadOnlyList<LanAdapter> Adapters() => _addresses
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => new LanAdapter(group.Key, group.First().Name,
                string.Join("、", group.Select(item => item.Address.ToString()))))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

        internal bool IsLocalPeer(IPAddress peer) => IsPrivate(peer) && !_ownAddresses.Contains(peer) &&
            _addresses.Any(item => item.Contains(peer));

        internal IPAddress? SourceFor(IPAddress peer) => RouteFor(peer)?.Address;

        internal LocalAddress? RouteFor(IPAddress peer)
        {
            if (!IsLocalPeer(peer) || GetBestInterface(BitConverter.ToUInt32(peer.GetAddressBytes()), out var index) != 0)
                return null;
            return _addresses.Where(item => item.Index == index && item.Contains(peer))
                .MaxBy(item => item.PrefixLength);
        }
    }

    private sealed record LocalAddress(string Id, string Name, int Index, IPAddress Address, int PrefixLength,
        string Gateway)
    {
        internal DeviceReconnectHint ToHint(IPEndPoint peer, DateTimeOffset verifiedAt) =>
            new(peer.Address.ToString(), peer.Port, Id, Address.ToString(), PrefixLength, Gateway, verifiedAt);

        internal bool Contains(IPAddress peer)
        {
            var remote = BinaryPrimitives.ReadUInt32BigEndian(peer.GetAddressBytes());
            var local = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
            var hostMask = uint.MaxValue >> PrefixLength;
            if ((local & ~hostMask) != (remote & ~hostMask)) return false;
            // /31 两端都可以使用。其余网段排除网络地址和定向广播地址。
            var host = remote & hostMask;
            return PrefixLength == 31 || (host != 0 && host != hostMask);
        }
    }
}
