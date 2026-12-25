using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>与已通过同账号认证的设备通信，调用持续到用户停止或对端结束。</summary>
public interface IDeviceTransport
{
    Task SyncClipboardAsync(TransferDevice device, IAsyncEnumerable<string> outgoing,
        Func<string, CancellationToken, Task> received, Action ready, CancellationToken cancellationToken);
}

public sealed class ClipboardUnavailableException()
    : Exception("请在对方设备的「互联互通」中开启剪贴板同步后重试。");
