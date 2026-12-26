using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    internal async Task<DeviceRingResult> SetRingAsync(TransferDevice device, DeviceRingCommand command,
        Action channelReady, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || PeerFullId == _account.FullId ||
            device.Id != $"{_endpoint}/{PeerFullId}" || (device.StableId != device.Id && device.StableId != PeerFullId))
            throw new TransferDeviceUnavailableException();
        // Lyra 类型 1 和 2 分别是小米手机和平板。类型已经过对端证书校验。
        if (_peerType is not (1 or 2)) return DeviceRingResult.Unsupported;

        // 电量和响铃共用 shared_channel 的通告、互斥槽及撤权信号。
        using var service = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (Interlocked.CompareExchange(ref _powerQuery, service, null) != null)
            throw new InvalidOperationException("手机共享通道正在使用中。");
        try
        {
            if (!_powerAvailable) return DeviceRingResult.Unsupported;
            await using var channel = await OpenMediaAsync(XiaomiLyraProtocol.SharedChannelService,
                XiaomiLyraProtocol.SharedChannelTrust, [], service.Token);
            channelReady();
            service.Token.ThrowIfCancellationRequested();
            if (!_powerAvailable) return DeviceRingResult.ServiceClosed;
            if (command.Start)
            {
                if (command.StopRequested.IsCancellationRequested) return DeviceRingResult.Cancelled;
                try
                {
                    return await XiaomiRingProtocol.ExchangeAsync(channel, true, _account.Uid, _deviceName,
                        command, service.Token);
                }
                catch (OperationCanceledException) when (command.StopRequested.IsCancellationRequested &&
                    !service.IsCancellationRequested)
                {
                    // 只有用户要求停止才在原通道上继续。先等原读取退出，再接收 StopRing 回执。
                }
            }
            service.Token.ThrowIfCancellationRequested();
            if (!_powerAvailable) return DeviceRingResult.ServiceClosed;
            return await XiaomiRingProtocol.ExchangeAsync(channel, false, _account.Uid, _deviceName,
                command, service.Token);
        }
        catch (OperationCanceledException) when (service.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return DeviceRingResult.ServiceClosed;
        }
        finally { _powerQuery = null; }
    }
}
