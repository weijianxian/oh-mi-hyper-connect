using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    private volatile bool _powerAvailable;
    private volatile CancellationTokenSource? _powerQuery;

    private void UpdatePowerCapability(NetworkDevice device)
    {
        _powerAvailable = XiaomiDevicePowerProtocol.IsAdvertised(device, PeerFullId);
        if (_powerAvailable) return;
        // 手机撤下共享服务后，即使很快重新通告，也不能采用先前通道上的迟到应答。
        try { _powerQuery?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal async Task<DevicePower?> GetDevicePowerAsync(TransferDevice device, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || _peerType == XiaomiLyraProtocol.OtherPcDeviceType ||
            PeerFullId == _account.FullId || device.Id != $"{_endpoint}/{PeerFullId}" ||
            (device.StableId != device.Id && device.StableId != PeerFullId))
            return null;

        // 每台设备同时只开一个共享通道查询。服务撤回和调用方取消都只关闭本次逻辑通道。
        using var query = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (Interlocked.CompareExchange(ref _powerQuery, query, null) != null) return null;
        try
        {
            if (!_powerAvailable) return null;
            DevicePower? result;
            await using (var channel = await OpenMediaAsync(
                XiaomiLyraProtocol.SharedChannelService, XiaomiLyraProtocol.SharedChannelTrust, [], query.Token))
            {
                query.CancelAfter(TimeSpan.FromSeconds(3));
                await channel.SendAsync(XiaomiDevicePowerProtocol.Request(), query.Token);
                var frame = await channel.ReceiveAsync(query.Token);
                result = XiaomiDevicePowerProtocol.ReadResponse(frame);
                MediaTrace.Log.Packet($"Power <- bytes={frame.Length} valid={result != null}");
            }
            query.Token.ThrowIfCancellationRequested();
            return result;
        }
        finally { _powerQuery = null; }
    }
}
