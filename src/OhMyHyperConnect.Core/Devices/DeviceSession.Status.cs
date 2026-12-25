using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace OhMyHyperConnect.Core.Devices;

public sealed partial class DeviceSession
{
    public async IAsyncEnumerable<DeviceStatus?> WatchDeviceStatusAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var latest = Channel.CreateBounded<DeviceStatus?>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        IDeviceStatusTransport source;
        CancellationTokenSource request;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            cancellationToken.ThrowIfCancellationRequested();
            source = transport as IDeviceStatusTransport ?? throw new NotSupportedException();
            request = CancellationTokenSource.CreateLinkedTokenSource(_stopQueries.Token, cancellationToken);
        }

        using (request)
        {
            var token = request.Token;
            token.ThrowIfCancellationRequested();
            var subscription = source.SubscribeDeviceStatus(device, latest.Writer);
            // 离线和弹层关闭都会立即移除监听，无需等界面消费完最后一个值。
            using var registration = token.Register(subscription.Dispose);
            try
            {
                await foreach (var status in latest.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    yield return status;
                }
            }
            finally
            {
                // 提前退出枚举时，由成功撤下取消回调的一方负责释放。
                if (registration.Unregister()) subscription.Dispose();
            }
        }
    }
}
