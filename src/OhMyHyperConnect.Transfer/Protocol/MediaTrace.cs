using System.Diagnostics.Tracing;

namespace OhMyHyperConnect.Transfer.Protocol;

// 只记本地定义的操作、数字状态和计数。控制正文、身份、密钥和媒体内容不进入诊断事件。
[EventSource(Name = "OhMyHyperConnect-Media")]
internal sealed class MediaTrace : EventSource
{
    internal static readonly MediaTrace Log = new();

    private MediaTrace() { }

    [Event(1, Level = EventLevel.Informational)]
    public void Packet(string message)
    {
        if (IsEnabled()) WriteEvent(1, message);
    }

    [NonEvent]
    internal void Service(string service, string stage)
    {
        if (!IsEnabled()) return;
        var operation = service switch
        {
            XiaomiCameraHardware.MetadataService => "CameraMetadata",
            XiaomiCameraHardware.CommandService => "CameraCommand",
            XiaomiCameraHardware.PeerService => "CameraMedia",
            XiaomiLyraProtocol.CastService => "CAST",
            XiaomiRemoteFileControl.Service => "DistributedFile",
            XiaomiRemoteFileControl.IndexService => "DistributedFileServer",
            XiaomiLyraProtocol.SharedChannelService => "SharedChannel",
            XiaomiLyraProtocol.NetworkingService => "Networking",
            XiaomiLyraProtocol.RecentAppsService => "RecentApps",
            XiaomiLyraProtocol.ShareTransferService => "MiExpress",
            _ => null
        };
        if (operation != null) Packet($"Lyra {operation} {stage}");
    }
}
