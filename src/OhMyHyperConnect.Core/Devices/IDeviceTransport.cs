using System.Threading.Channels;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>与已通过同账号认证的设备通信，调用持续到用户停止或对端结束。</summary>
public interface IDeviceTransport
{
    Task SyncClipboardAsync(TransferDevice device, IAsyncEnumerable<string> outgoing,
        Func<string, CancellationToken, Task> received, Action ready, CancellationToken cancellationToken);

    /// <summary>按顺序读取完整的应用选择，每次变更递增 SelectionVersion。先确认再交付，展示成功由核心判断。</summary>
    Task SyncNotificationsAsync(TransferDevice device, IReadOnlyList<string> packages,
        Action<NotificationSubscription> subscribed, Action<PhoneNotification> received, CancellationToken cancellationToken,
        ChannelReader<IReadOnlyList<string>>? selections = null);

    /// <summary>接收手机桌面，并在本次会话内发送输入。MPEG-TS 数据只在回调期间有效。</summary>
    Task MirrorScreenAsync(TransferDevice device, Action<ReadOnlyMemory<byte>> display,
        CancellationToken cancellationToken, ChannelReader<ScreenInput>? input = null);

    /// <summary>在同步交付后查询当前播放器是否需要新的关键帧。旧适配器仍可按原接口交付。</summary>
    Task MirrorScreenAsync(TransferDevice device, Action<ReadOnlyMemory<byte>> display,
        CancellationToken cancellationToken, ChannelReader<ScreenInput>? input, Func<bool>? needsKeyFrame) =>
        MirrorScreenAsync(device, display, cancellationToken, input);
}

public sealed class ClipboardUnavailableException()
    : Exception("请在对方设备的「互联互通」中开启剪贴板同步后重试。");

public sealed class ScreenLimitException()
    : Exception("手机已达到投屏数量上限，请先结束其他投屏。");

/// <summary>只传递适配器为当前投屏阶段准备的提示，底层异常不展示给用户。</summary>
public sealed class ScreenConnectionException(string message, Exception inner)
    : Exception(message, inner);
