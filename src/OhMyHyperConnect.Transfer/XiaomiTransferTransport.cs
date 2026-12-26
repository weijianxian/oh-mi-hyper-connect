using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport(XiaomiAccountService account) : ITransferTransport, IDeviceTransport
{
    public Task SyncClipboardAsync(TransferDevice device, IAsyncEnumerable<string> outgoing,
        Func<string, CancellationToken, Task> received, Action ready, CancellationToken cancellationToken) =>
        UseDeviceAsync(device, (client, token) => client.SyncClipboardAsync(outgoing, received, ready, token),
            cancellationToken);

    public Task SyncNotificationsAsync(TransferDevice device, IReadOnlyList<string> packages,
        Action<NotificationSubscription> subscribed, Action<PhoneNotification> received, CancellationToken cancellationToken,
        ChannelReader<IReadOnlyList<string>>? selections = null) =>
        UseDeviceAsync(device, (client, token) => client.SyncNotificationsAsync(packages, subscribed, received, token, selections),
            cancellationToken);

    public Task MirrorScreenAsync(TransferDevice device, Action<ReadOnlyMemory<byte>> display,
        CancellationToken cancellationToken, ChannelReader<ScreenInput>? input = null) =>
        MirrorScreenAsync(device, display, cancellationToken, input, null);

    public Task MirrorScreenAsync(TransferDevice device, Action<ReadOnlyMemory<byte>> display,
        CancellationToken cancellationToken, ChannelReader<ScreenInput>? input, Func<bool>? needsKeyFrame) =>
        UseDeviceAsync(device, (client, token) => client.MirrorScreenAsync(display, token, input, needsKeyFrame),
            cancellationToken);

    public Task<IReadOnlyList<TransferDevice>> DiscoverAsync(CancellationToken cancellationToken) =>
        DiscoverAsync([], cancellationToken);

    public async Task<IReadOnlyList<TransferDevice>> DiscoverAsync(IReadOnlyList<RememberedDevice> remembered,
        CancellationToken cancellationToken)
    {
        var adapterId = await account.LoadLanAdapterIdAsync(cancellationToken);
        var endpoints = await XiaomiLyraDiscovery.DiscoverAsync(TimeSpan.FromSeconds(4), cancellationToken, adapterId);
        // 用户在查询期间切换网卡时，旧结果不能再触发新的接收监听。
        var current = await account.LoadLanAdapterIdAsync(cancellationToken);
        if (!string.Equals(adapterId, current, StringComparison.OrdinalIgnoreCase)) return [];
        var candidates = XiaomiLyraDiscovery.Candidates(endpoints, remembered, adapterId);
        MediaTrace.Log.Packet($"Discovery mdns={endpoints.Count} cached={candidates.Count - endpoints.Count}");
        return candidates;
    }

    public async Task SendAsync(
        TransferDevice device, IReadOnlyList<string> paths, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        try
        {
            var files = await XiaomiOutgoingFile.PrepareAsync(paths, report, cancellationToken);
            await UseDeviceAsync(device, (client, token) => client.SendFilesAsync(files, report, token),
                cancellationToken);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("发送超时，请检查设备连接。", error);
        }
    }

    public Task<IReadOnlyList<string>> ReceiveAsync(
        TransferDevice device, Action<TransferDevice> authenticated,
        Func<IReadOnlyList<TransferFile>, Task<string?>> confirm, Action<TransferProgress> report,
        CancellationToken cancellationToken) =>
        ReceiveBatchAsync(device, authenticated, ReceiveDestination.FromFolder(confirm), report, cancellationToken);

    public async Task<IReadOnlyList<string>> ReceiveBatchAsync(
        TransferDevice device, Action<TransferDevice> authenticated,
        Func<IReadOnlyList<TransferFile>, Task<ReceiveDestination?>> confirm, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        try
        {
            var endpoint = GetEndpoint(device.Id);
            using var identity = await account.OpenAsync(receive: true, cancellationToken);
            var localName = await account.LoadDeviceNameAsync(cancellationToken);
            var adapterId = await account.LoadLanAdapterIdAsync(cancellationToken);
            await using var client = await XiaomiLyraClient.ConnectAsync(
                identity, endpoint, localName.DisplayName, cancellationToken, publishReceive: true, adapterId: adapterId,
                reconnect: device.ReconnectHint == null ? null : device);
            var name = string.IsNullOrWhiteSpace(client.PeerName) ? device.Name : client.PeerName;
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) name = "小米设备";
            TrackDeviceStatus(client);
            authenticated(new TransferDevice($"{endpoint}/{client.PeerFullId}", name)
            {
                StableId = client.PeerFullId,
                ReconnectHint = client.ReconnectHint
            });
            return await client.ReceiveBatchAsync(confirm, report, cancellationToken);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("接收超时，请检查设备连接。", error);
        }
    }

    private static IPEndPoint GetEndpoint(string address)
    {
        if (!IPEndPoint.TryParse(address, out var endpoint) ||
            endpoint.AddressFamily != AddressFamily.InterNetwork || endpoint.Port == 0)
            throw new InvalidDataException("设备地址无效，请刷新设备列表。");
        return endpoint;
    }
}
