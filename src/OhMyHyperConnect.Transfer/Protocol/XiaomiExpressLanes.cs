// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiExpressLanes : IAsyncDisposable
{
    readonly TcpClient[] _clients;
    readonly byte[] _key;
    int _next;

    XiaomiExpressLanes(TcpClient[] clients, byte[] key)
    {
        _clients = clients;
        _key = key;
    }

    internal static async Task<XiaomiExpressLanes> ConnectAsync(
        IPAddress localIp, IPAddress peerIp, ushort port, int count,
        byte[] key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        XiaomiLyraDiscovery.VerifyRoute(localIp, peerIp);
        var clients = new List<TcpClient>(count);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            for (var index = 0; index < count; index++)
            {
                var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                clients.Add(client);
                client.Client.Bind(new IPEndPoint(localIp, 0));
                await client.ConnectAsync(peerIp, port, timeout.Token);
            }
            return new XiaomiExpressLanes(clients.ToArray(), key);
        }
        catch
        {
            foreach (var client in clients) client.Dispose();
            throw;
        }
    }

    internal async Task SendAsync(
        bool parallel, int streamId, long offset, ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        var index = parallel ? _next : 0;
        if (parallel) _next = (_next + 1) % _clients.Length;
        var packet = XiaomiMiExpress.TcpPacket(
            _key, streamId, offset, data.Span);
        await _clients[index].GetStream().WriteAsync(packet, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        foreach (var client in _clients) client.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class XiaomiExpressReceiveLanes : IAsyncDisposable
{
    readonly TcpListener _listener;
    readonly IPAddress _peerIp;
    readonly byte[] _key;
    readonly int _count;
    readonly Channel<XiaomiFileChunk> _chunks =
        Channel.CreateBounded<XiaomiFileChunk>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    readonly CancellationTokenSource _lifecycle = new();
    readonly TaskCompletionSource _connected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly List<Task> _readers = [];
    readonly Task _acceptLoop;

    XiaomiExpressReceiveLanes(
        TcpListener listener, IPAddress peerIp, byte[] key, int count)
    {
        _listener = listener;
        _peerIp = peerIp;
        _key = key;
        _count = count;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = AcceptAsync();
    }

    internal int Port { get; }

    internal static XiaomiExpressReceiveLanes Bind(
        IPAddress localIp, IPAddress peerIp, byte[] key, int count)
    {
        XiaomiLyraDiscovery.VerifyRoute(localIp, peerIp);
        var listener = new TcpListener(localIp, 0);
        listener.Start(16);
        return new XiaomiExpressReceiveLanes(listener, peerIp, key, count);
    }

    async Task AcceptAsync()
    {
        try
        {
            while (_readers.Count < _count)
            {
                var client = await _listener.AcceptTcpClientAsync(
                    _lifecycle.Token);
                var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
                if (!remote.Address.Equals(_peerIp))
                {
                    client.Dispose();
                    continue;
                }
                client.NoDelay = true;
                _readers.Add(ReadLaneAsync(client, _lifecycle.Token));
            }
            _listener.Stop();
            _connected.TrySetResult();
            await Task.WhenAll(_readers);
            _chunks.Writer.TryComplete();
        }
        catch (Exception error)
        {
            if (_lifecycle.IsCancellationRequested)
                _connected.TrySetCanceled(_lifecycle.Token);
            else
                _connected.TrySetException(error);
            _chunks.Writer.TryComplete(error);
        }
    }

    async Task ReadLaneAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            var stream = client.GetStream();
            var header = new byte[10];
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(header, cancellationToken);
                    if (read == 0) break;
                    if (read < header.Length)
                        await stream.ReadExactlyAsync(header.AsMemory(read), cancellationToken);
                    var length = BinaryPrimitives.ReadUInt32BigEndian(
                        header.AsSpan(6));
                    if (length is < 30 or > 16 * 1024 * 1024)
                        throw new InvalidDataException(
                            "Invalid MiExpress TCP packet length");
                    var body = new byte[length];
                    await stream.ReadExactlyAsync(body, cancellationToken);
                    var chunk = XiaomiMiExpress.DecodeTcp(_key, body);
                    await _chunks.Writer.WriteAsync(chunk, cancellationToken);
                }
            }
            catch (Exception error)
            {
                if (!cancellationToken.IsCancellationRequested)
                    _chunks.Writer.TryComplete(error);
            }
        }
    }

    internal async Task WaitConnectedAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await _connected.Task.WaitAsync(timeout.Token);
    }

    internal async ValueTask<XiaomiFileChunk> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _chunks.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException error)
        {
            throw new EndOfStreamException("文件传输连接已中断。", error.InnerException);
        }
    }

    internal void CheckFinished()
    {
        if (_chunks.Reader.TryPeek(out _))
            throw new InvalidDataException("传输结束后收到额外的文件分块。");
        if (_chunks.Reader.Completion.IsFaulted)
            throw new IOException("文件传输连接异常。", _chunks.Reader.Completion.Exception);
    }

    public async ValueTask DisposeAsync()
    {
        _lifecycle.Cancel();
        _listener.Stop();
        _chunks.Writer.TryComplete();
        await _acceptLoop;
        await Task.WhenAll(_readers);
        _lifecycle.Dispose();
    }
}
