using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    // 顺序取自 xiaomi-interconnect 的 runtime/ui_commands/mirror.rs::query_recent_apps。
    private static readonly uint[] RecentAppsTrustLevels =
    [
        XiaomiLyraProtocol.PairTrust,
        XiaomiLyraProtocol.SameGroupTrust,
        XiaomiLyraProtocol.SharedTrust
    ];

    internal async Task<IReadOnlyList<RecentPhoneApp>> GetRecentAppsAsync(
        TransferDevice device, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true)
            throw new InvalidOperationException("读取最近应用需要已认证的 PC 主连接。");

        // 旧调用方的 StableId 默认为连接标识。显式提供的稳定身份还须与证书一致。
        if (_peerType == XiaomiLyraProtocol.OtherPcDeviceType || PeerFullId == _account.FullId ||
            device.Id != $"{_endpoint}/{PeerFullId}" || (device.StableId != device.Id && device.StableId != PeerFullId))
            throw new TransferDeviceUnavailableException();

        // RecentApps 使用独立的单次 RPC，与投屏桌面及其备用通道分别管理。
        await using var channel = await OpenWithTrustAsync(XiaomiLyraProtocol.RecentAppsService, RecentAppsTrustLevels,
            (trust, attempt) => OpenMediaAsync(XiaomiLyraProtocol.RecentAppsService, trust, [], attempt), token);
        token.ThrowIfCancellationRequested();
        await channel.SendAsync(XiaomiRecentAppsProtocol.Request(), token);
        using var response = CancellationTokenSource.CreateLinkedTokenSource(token);
        response.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            return await XiaomiRecentAppsProtocol.ReadAsync(channel, response.Token);
        }
        catch (OperationCanceledException error) when (response.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("等待手机返回最近应用超时。", error);
        }
    }
}
