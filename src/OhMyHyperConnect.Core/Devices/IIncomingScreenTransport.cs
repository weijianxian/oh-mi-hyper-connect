using System.Threading.Channels;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>适配器为每次手机投屏请求创建的对象，仅凭原始引用领取一次。</summary>
public sealed class ScreenInvitation
{
    /// <summary>手机仅请求建立互联通道，尚未明确指定要共享的内容。</summary>
    public bool IsConnectionRequest { get; init; }
}

public interface IIncomingScreenTransport
{
    /// <summary>监听已认证设备的投屏请求。撤回邀请时取消其回调，断线时结束本次监听。</summary>
    Task ListenForScreenAsync(TransferDevice device, Func<ScreenInvitation, CancellationToken, Task<bool>> offer,
        CancellationToken cancellationToken);

    /// <summary>领取邀请对应的通道。窗口可在确认回调返回前启动，适配器须等确认后才请求桌面。</summary>
    Task MirrorScreenAsync(TransferDevice device, ScreenInvitation invitation, Action<ReadOnlyMemory<byte>> display,
        CancellationToken cancellationToken, ChannelReader<ScreenInput> input, Func<bool>? needsKeyFrame);
}
