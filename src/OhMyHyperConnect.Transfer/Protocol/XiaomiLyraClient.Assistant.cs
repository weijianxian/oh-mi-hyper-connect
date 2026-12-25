using Hyperclix.Proto.Lyra;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    // 在认证 Networking 的读取循环中、应用本次设备快照前观察。只有原有的同步路径可以写入映射。
    private void TraceAssistantServices(XiaomiLogical logical, NetworkingEnvelope message)
    {
        if (!MediaTrace.Log.IsEnabled() || _publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            logical != _networking || logical.Phase != 3 || logical.Auth is not { Complete: true } auth ||
            logical.Closed.IsCancellationRequested || _lifecycle.IsCancellationRequested ||
            auth.PeerFullId == _account.FullId) return;

        var summary = XiaomiAssistantProtocol.DescribeAdvertisement(message, auth.PeerFullId, _peerType, _account.AccountId);
        if (summary == null) return;
        bool advertised = _ownDevice.Services.Any(service => service.App == XiaomiAssistantProtocol.Package &&
            service.Name == XiaomiMessageCenter.Assistant && service.Status == 1);
        MediaTrace.Log.Packet($"Peer <- assistant local={advertised} mappedBefore={_assistantPhone != null} {summary}");
    }
}
