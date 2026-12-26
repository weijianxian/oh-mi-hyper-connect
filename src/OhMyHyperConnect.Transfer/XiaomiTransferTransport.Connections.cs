using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport
{
    private readonly Lock _connectionsGate = new();
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);

    // PC 身份对同一设备只建一条主连接。各功能独立取消，最后一个使用者负责断开。
    private async Task UseDeviceAsync(TransferDevice device,
        Func<XiaomiLyraClient, CancellationToken, Task> run, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Connection connection;
        lock (_connectionsGate)
        {
            if (!_connections.TryGetValue(device.Id, out connection!))
            {
                connection = new Connection(account, device.Id);
                _connections.Add(device.Id, connection);
            }
            connection.Users++;
        }
        try
        {
            var client = await connection.Client.WaitAsync(token);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, client.Disconnected);
            request.Token.ThrowIfCancellationRequested();
            TrackDeviceStatus(client);
            await run(client, request.Token);
        }
        finally
        {
            bool last;
            lock (_connectionsGate)
            {
                last = --connection.Users == 0;
                if (last) _connections.Remove(device.Id);
            }
            if (last) await connection.DisposeAsync();
        }
    }

    private sealed class Connection : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        private XiaomiLyraAccount? _identity;
        public Task<XiaomiLyraClient> Client { get; }
        public int Users { get; set; }

        public Connection(XiaomiAccountService account, string id)
        {
            Client = Task.Run(() => ConnectAsync(account, id, _lifetime.Token));
        }

        private async Task<XiaomiLyraClient> ConnectAsync(
            XiaomiAccountService account, string id, CancellationToken token)
        {
            var separator = id.IndexOf('/');
            if (separator <= 0) throw new TransferDeviceUnavailableException();
            var endpoint = GetEndpoint(id[..separator]);
            _identity = await account.OpenAsync(receive: false, token);
            var localName = await account.LoadDeviceNameAsync(token);
            var client = await XiaomiLyraClient.ConnectAsync(_identity, endpoint, localName.DisplayName, token);
            // 局域网地址可能已分配给其他设备。只接受首次认证时绑定的完整证书身份。
            if (client.PeerFullId == id[(separator + 1)..]) return client;
            await client.DisposeAsync();
            throw new TransferDeviceUnavailableException();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _lifetime.CancelAsync();
                // 最后一个等待者可能取消在握手中途，仍需等建连结束并回收资源。
                await ((Task)Client).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (Client.IsCompletedSuccessfully) await Client.Result.DisposeAsync();
            }
            finally
            {
                _identity?.Dispose();
                _lifetime.Dispose();
            }
        }
    }
}
