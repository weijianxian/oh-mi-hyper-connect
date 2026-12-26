// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Unicode;
using Makaretu.Dns;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>Discovers Xiaomi HyperConnect endpoints through the Lyra mDNS service.</summary>
internal static partial class XiaomiLyraDiscovery
{
    const string ServiceName = "_lyra-mdns._udp.local.";
    const string GenericServiceName = "_mi-connect._udp.local.";

    internal static async Task<IReadOnlyList<XiaomiLyraEndpoint>> DiscoverAsync(
        TimeSpan timeout, CancellationToken cancellationToken = default, string? adapterId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var network = new LocalNetwork(adapterId);
        if (network.InterfaceIds.Count == 0) return [];

        var found = new Dictionary<string, MutableEndpoint>(StringComparer.OrdinalIgnoreCase);
        var gate = new object();
        using var mdns = new MulticastService(
            nics => nics.Where(nic => network.InterfaceIds.Contains(nic.Id)))
        {
            UseIpv6 = false,
            IgnoreDuplicateMessages = false,
        };
        mdns.AnswerReceived += (_, args) =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested ||
                    args.RemoteEndPoint is not IPEndPoint sender || !network.IsLocalPeer(sender.Address)) return;
                lock (gate) Merge(args.Message, found, network);
            }
            catch (FormatException) { /* Ignore malformed multicast records. */ }
        };
        cancellationToken.ThrowIfCancellationRequested();
        mdns.Start();
        var deadline = DateTimeOffset.UtcNow + timeout;
        try
        {
            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                mdns.SendQuery(new DomainName(ServiceName), DnsClass.IN, DnsType.PTR);
                mdns.SendQuery(
                    new DomainName(GenericServiceName), DnsClass.IN, DnsType.PTR);

                // Ask for unicast replies as well. Some HyperOS versions answer
                // the standard multicast query but Windows does not deliver the
                // multicast response to every bound socket consistently.
                var unicast = new Message();
                unicast.Questions.Add(new Question
                {
                    Name = new DomainName(ServiceName),
                    Type = DnsType.PTR,
                    Class = (DnsClass)0x8001,
                });
                unicast.Questions.Add(new Question
                {
                    Name = new DomainName(GenericServiceName),
                    Type = DnsType.PTR,
                    Class = (DnsClass)0x8001,
                });
                mdns.SendQuery(unicast);
                var remaining = deadline - DateTimeOffset.UtcNow;
                await Task.Delay(QueryDelay(remaining), cancellationToken);
            }
        }
        finally { mdns.Stop(); }

        cancellationToken.ThrowIfCancellationRequested();
        // 查询期间网卡可能断开或续租。发布前按同一标识重新读取地址和系统路由。
        var current = new LocalNetwork(adapterId);
        lock (gate)
        {
            var peers = found.Values.Where(item => item.Port != 0 && item.Address is not null &&
                item.AppData is { DeviceType: not (4 or 14 or 21) }).ToArray();
            var reachable = peers.Where(item => current.SourceFor(item.Address!) != null)
                .Select(item => item.Build()).DistinctBy(item => (item.Ip, item.Port)).ToArray();
            MediaTrace.Log.Packet($"Discovery adapters={current.InterfaceIds.Count} services={found.Count} complete={peers.Length} reachable={reachable.Length}");
            if (adapterId != null && peers.Length > 0 && reachable.Length == 0)
                throw new LanAdapterException("当前网络无法通过所选网卡连接设备，请检查系统路由或在设置中改为自动选择。");
            return reachable;
        }
    }

    internal static TimeSpan QueryDelay(TimeSpan remaining) =>
        remaining <= TimeSpan.Zero ? TimeSpan.Zero
        : remaining < TimeSpan.FromMilliseconds(750) ? remaining
        : TimeSpan.FromMilliseconds(750);

    internal static XiaomiLyraAppData? ParseAppData(ReadOnlySpan<byte> encoded)
    {
        // 部分 HyperOS 广播省略所有尾部填充。已有等号时交给标准解码器校验，避免修补错误填充。
        var text = Encoding.ASCII.GetString(encoded).Trim();
        if (!text.Contains('='))
        {
            int remainder = text.Count(c => !char.IsWhiteSpace(c)) % 4;
            if (remainder == 1) return null;
            if (remainder == 2) text += "==";
            if (remainder == 3) text += "=";
        }
        byte[] data;
        try { data = Convert.FromBase64String(text); }
        catch (FormatException) { return null; }
        if (data.Length < 7) return null;

        // v3 的扩展区内即使出现形似端口的字节也不能当作 TLV。
        if (data[0] == 3)
            return data.Length >= 10 ? ParseFields(data, 10 + data[9]) : null;

        if (data[0] == 2 && data[1] == 0x41)
        {
            if (data.Length < 11) return null;
            // 旧版的名称头 02 05 也可解释为 517 字节扩展。优先采用扩展后完整且带端口的 TLV 链。
            int end = 11 + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(9));
            return ParseFields(data, end) ?? ParseFields(data, 9, requireLegacyStart: true);
        }

        int offset = 7;
        if ((data[1] & 1) != 0) offset += 2;
        if ((data[1] & 2) != 0) offset += 2;
        if ((data[1] & 4) != 0) offset += 3;
        return ParseFields(data, offset);
    }

    static XiaomiLyraAppData? ParseFields(ReadOnlySpan<byte> data, int offset, bool requireLegacyStart = false)
    {
        string name = "";
        int port = 0;
        while (offset < data.Length)
        {
            if (data.Length - offset < 2) return null;
            int kind = data[offset++];
            int length = data[offset++];
            if (offset + length > data.Length) return null;
            var value = data.Slice(offset, length);
            if (kind == 2)
            {
                name = Encoding.UTF8.GetString(value);
                if (requireLegacyStart && (!Utf8.IsValid(value) || string.IsNullOrWhiteSpace(name) ||
                    name.Any(char.IsControl))) return null;
            }
            else if (kind == 10 && length >= 3 && (value[0] & 1) != 0)
            {
                port = value[1] << 8 | value[2];
                if (requireLegacyStart && port == 0) return null;
            }
            else if (requireLegacyStart) return null;
            requireLegacyStart = false;
            offset += length;
        }
        return port is > 0 and <= ushort.MaxValue
            ? new XiaomiLyraAppData(name, port, data[2])
            : null;
    }

    static void Merge(
        Message message, Dictionary<string, MutableEndpoint> found, LocalNetwork network)
    {
        var records = message.Answers
            .Concat(message.AdditionalRecords)
            .Concat(message.AuthorityRecords)
            .ToArray();

        foreach (var ptr in records.OfType<PTRRecord>())
        {
            var instance = ptr.DomainName.ToString();
            if (IsLyra(instance)) Get(found, instance);
        }

        foreach (var srv in records.OfType<SRVRecord>())
        {
            var instance = srv.Name.ToString();
            if (!IsLyra(instance)) continue;
            var item = Get(found, instance);
            item.Port = srv.Port;
            item.Target = srv.Target.ToString();
        }

        foreach (var txt in records.OfType<TXTRecord>())
        {
            var instance = txt.Name.ToString();
            if (!IsLyra(instance)) continue;
            var item = Get(found, instance);
            // HyperOS may split AppData across several TXT strings. Other TXT
            // keys (MediumType, DebugInfo and so on) must not be appended to the
            // Base64 payload.
            var appData = JoinedAppData(txt.Strings);
            if (appData.Length > 0 && ParseAppData(Encoding.ASCII.GetBytes(appData)) is { } parsed)
                item.AppData = parsed;
        }

        var addresses = records.OfType<ARecord>()
            .Where(record => network.IsLocalPeer(record.Address))
            .GroupBy(record => record.Name.ToString(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Address, StringComparer.OrdinalIgnoreCase);
        foreach (var item in found.Values)
        {
            if (item.Target is not null && addresses.TryGetValue(item.Target, out var address))
                item.Address = address;
        }
    }

    static bool IsLyra(string instance)
    {
        var name = instance.TrimEnd('.');
        return name.EndsWith("." + ServiceName.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("." + GenericServiceName.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    }

    static MutableEndpoint Get(Dictionary<string, MutableEndpoint> found, string instance)
    {
        if (!found.TryGetValue(instance, out var item))
            found[instance] = item = new MutableEndpoint(instance);
        return item;
    }

    internal static string JoinedAppData(IEnumerable<string> strings) =>
        string.Concat(strings
            .Where(text => text.StartsWith(
                "AppData=", StringComparison.OrdinalIgnoreCase))
            .Select(text => text[8..]));

    internal static bool IsVirtual(string name, string description)
    {
        var text = name + " " + description;
        return new[]
        {
            "vEthernet", "Hyper-V", "WSL", "VirtualBox", "VMware", "ZeroTier",
            "OpenVPN", "WireGuard", "Tailscale", "TAP-Windows", "Virtual",
        }.Any(token => text.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    static bool IsPrivate(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b.Length == 4 &&
            (b[0] == 10 ||
             b[0] == 172 && b[1] is >= 16 and <= 31 ||
             b[0] == 192 && b[1] == 168);
    }

    sealed class MutableEndpoint(string instance)
    {
        public int Port { get; set; }
        public string? Target { get; set; }
        public IPAddress? Address { get; set; }
        public XiaomiLyraAppData? AppData { get; set; }
        public XiaomiLyraEndpoint Build() =>
            new(Address!.ToString(), AppData!.Port, AppData.Name, AppData.DeviceType, instance);
    }
}

internal sealed record XiaomiLyraAppData(string Name, int Port, byte DeviceType);
internal sealed record XiaomiLyraEndpoint(
    string Ip, int Port, string Name, byte DeviceType, string Instance);
