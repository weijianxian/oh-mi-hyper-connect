using System.Net;
using System.Net.Sockets;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Transfer;

public sealed class XiaomiTransferTransport(XiaomiAccountService account) : ITransferTransport
{
    public async Task<IReadOnlyList<TransferDevice>> DiscoverAsync(CancellationToken cancellationToken)
    {
        var endpoints = await XiaomiLyraDiscovery.DiscoverAsync(TimeSpan.FromSeconds(4), cancellationToken);
        return endpoints.Select(item => new TransferDevice($"{item.Ip}:{item.Port}", item.Name.Trim())).ToArray();
    }

    public async Task SendAsync(
        TransferDevice device, IReadOnlyList<string> paths, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        try
        {
            var separator = device.Id.IndexOf('/');
            if (separator <= 0) throw new TransferDeviceUnavailableException();
            var endpoint = GetEndpoint(device.Id[..separator]);
            var expectedId = device.Id[(separator + 1)..];
            using var identity = await account.OpenAsync(receive: false, cancellationToken);
            var files = await XiaomiOutgoingFile.PrepareAsync(paths, report, cancellationToken);
            await using var client = await XiaomiLyraClient.ConnectAsync(
                identity, endpoint, Environment.MachineName, cancellationToken);
            // 局域网地址可能重新分配，发送文件清单前再次核对证书中的完整设备身份。
            if (client.PeerFullId != expectedId) throw new TransferDeviceUnavailableException();
            await client.SendFilesAsync(files, report, cancellationToken);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("发送超时，请检查设备连接。", error);
        }
    }

    public async Task<IReadOnlyList<string>> ReceiveAsync(
        TransferDevice device, string destination, Action<TransferDevice> authenticated,
        Func<IReadOnlyList<TransferFile>, Task<bool>> confirm, Action<TransferProgress> report,
        CancellationToken cancellationToken)
    {
        try
        {
            var endpoint = GetEndpoint(device.Id);
            using var identity = await account.OpenAsync(receive: true, cancellationToken);
            await using var client = await XiaomiLyraClient.ConnectAsync(
                identity, endpoint, Environment.MachineName, cancellationToken, publishReceive: true);
            var name = string.IsNullOrWhiteSpace(client.PeerName) ? device.Name : client.PeerName;
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) name = "小米设备";
            authenticated(new TransferDevice($"{endpoint}/{client.PeerFullId}", name));
            return await client.ReceiveFilesAsync(destination, confirm, report, cancellationToken);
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
