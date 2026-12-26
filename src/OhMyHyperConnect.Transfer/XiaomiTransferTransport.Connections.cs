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
        while (true)
        {
            Connection connection;
            Task? retiring = null;
            var reusedClient = false;
            lock (_connectionsGate)
            {
                token.ThrowIfCancellationRequested();
                if (!_connections.TryGetValue(device.Id, out connection!))
                {
                    connection = new Connection(account, device.Id);
                    _connections.Add(device.Id, connection);
                }
                else if (connection.IsRetiring)
                {
                    retiring = connection.Released.Task;
                }
                else
                {
                    reusedClient = connection.Client.IsCompletedSuccessfully;
                    connection.Users++;
                }
            }

            // 等待者不占用旧连接的引用，取消等待也不影响其他功能。
            if (retiring != null)
            {
                await retiring.WaitAsync(token);
                continue;
            }

            try
            {
                var client = await connection.Client.WaitAsync(token);
                var disconnected = client.Disconnected;
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token, disconnected);
                token.ThrowIfCancellationRequested();
                TrackDeviceStatus(client);
                // 复用时可能刚出锁就断线。先归还引用再重新获取，只在业务启动前重选连接。
                if (reusedClient && disconnected.IsCancellationRequested) continue;
                request.Token.ThrowIfCancellationRequested();
                await run(client, request.Token);
                return;
            }
            finally
            {
                await ReleaseConnectionAsync(device.Id, connection);
            }
        }
    }

    private async Task ReleaseConnectionAsync(string id, Connection connection)
    {
        lock (_connectionsGate)
        {
            // 归零后保留缓存项，直到握手、读循环和密钥都已清理。
            if (--connection.Users != 0) return;
        }

        try
        {
            await connection.DisposeAsync();
        }
        finally
        {
            lock (_connectionsGate)
            {
                if (_connections.TryGetValue(id, out var current) && ReferenceEquals(current, connection))
                    _connections.Remove(id);
            }
            connection.Released.TrySetResult();
        }
    }

    private sealed class Connection : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        private XiaomiLyraAccount? _identity;
        public Task<XiaomiLyraClient> Client { get; }
        public int Users { get; set; } = 1;
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // 仅在池锁内读取。最后一个使用者归还后，客户端的令牌源可能已释放。
        public bool IsRetiring => Users == 0 || Client.IsCompleted &&
            (!Client.IsCompletedSuccessfully || Client.Result.Disconnected.IsCancellationRequested);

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
            var adapterId = await account.LoadLanAdapterIdAsync(token);
            var client = await XiaomiLyraClient.ConnectAsync(_identity, endpoint, localName.DisplayName, token,
                adapterId: adapterId);
            // 局域网地址可能已分配给其他设备。只接受首次认证时绑定的完整证书身份。
            if (client.PeerFullId == id[(separator + 1)..]) return client;
            await client.DisposeAsync();
            throw new TransferDeviceUnavailableException();
        }

        public async ValueTask DisposeAsync()
        {
            using var lifetime = _lifetime;
            try
            {
                await lifetime.CancelAsync();
            }
            finally
            {
                // 取消时握手可能尚未结束。即使取消回调失败，也要等建连结束后再回收身份。
                await ((Task)Client).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                using var identity = _identity;
                if (Client.IsCompletedSuccessfully) await Client.Result.DisposeAsync();
            }
        }
    }
}
