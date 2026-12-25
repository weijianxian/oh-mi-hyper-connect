using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Transfer;

public sealed partial class XiaomiTransferTransport : IDeviceStatusTransport
{
    private readonly Lock _statusGate = new();
    private readonly HashSet<XiaomiLyraClient> _statusSources = [];
    private event Action? StatusSourcesChanged;

    // 文件接收和 PC 业务各自在认证成功后登记。只跟随原连接的生命周期，不增加 Users。
    private void TrackDeviceStatus(XiaomiLyraClient client)
    {
        var disconnected = client.Disconnected;
        lock (_statusGate)
        {
            if (disconnected.IsCancellationRequested || !_statusSources.Add(client)) return;
            disconnected.UnsafeRegister(_ =>
            {
                lock (_statusGate)
                {
                    _statusSources.Remove(client);
                    StatusSourcesChanged?.Invoke();
                }
            }, null);
            StatusSourcesChanged?.Invoke();
        }
    }

    public IDisposable SubscribeDeviceStatus(TransferDevice device, ChannelWriter<DeviceStatus?> updates)
    {
        var subscription = new StatusSubscription(this, device, updates);
        lock (_statusGate)
        {
            StatusSourcesChanged += subscription.Attach;
            subscription.Attach();
        }
        return subscription;
    }

    private sealed class StatusSubscription(XiaomiTransferTransport owner, TransferDevice device,
        ChannelWriter<DeviceStatus?> updates) : IDisposable
    {
        private XiaomiLyraClient[] _sources = [];
        private long _lastScreenAt;
        private DeviceStatus? _published;
        private bool _hasSnapshot;
        private bool _disposed;

        // 登记、断开和首个快照在同一把锁内交接。订阅期间接收监听也可能因收完文件而重建。
        internal void Attach()
        {
            foreach (var source in _sources) source.DeviceStatusChanged -= Publish;
            _sources = [.. owner._statusSources.Where(source => source.MatchesStatusDevice(device))];
            foreach (var source in _sources) source.DeviceStatusChanged += Publish;
            Publish();
        }

        private void Publish()
        {
            lock (owner._statusGate)
            {
                if (_disposed) return;
                DeviceStatus? current = null;
                string? model = null;
                long screenAt = 0;
                foreach (var source in _sources)
                {
                    if (!source.MatchesStatusDevice(device)) continue;
                    var snapshot = source.ReadDeviceStatus();
                    model ??= snapshot.Status.Model;
                    if (current != null && snapshot.ScreenAt <= screenAt) continue;
                    current = snapshot.Status;
                    screenAt = snapshot.ScreenAt;
                }

                // 同一端点可能同时有两条已认证线路。较新的线路结束后，旧读数不能覆盖已收到的变化。
                if (current != null)
                {
                    current = current with
                    {
                        Model = current.Model ?? model,
                        IsScreenOn = screenAt < _lastScreenAt ? null : current.IsScreenOn
                    };
                    _lastScreenAt = Math.Max(_lastScreenAt, screenAt);
                }
                if (_hasSnapshot && _published == current) return;
                _published = current;
                _hasSnapshot = updates.TryWrite(current);
            }
        }

        public void Dispose()
        {
            lock (owner._statusGate)
            {
                if (_disposed) return;
                _disposed = true;
                owner.StatusSourcesChanged -= Attach;
                foreach (var source in _sources) source.DeviceStatusChanged -= Publish;
                _sources = [];
                _published = null;
            }
        }
    }
}
