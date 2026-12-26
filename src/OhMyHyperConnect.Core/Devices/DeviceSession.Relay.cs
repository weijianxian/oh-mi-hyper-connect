namespace OhMyHyperConnect.Core.Devices;

public sealed partial class DeviceSession
{
    private Task _relayQueryFinished = Task.CompletedTask;

    public Task<AppRelayPreview?> GetAppRelayAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (transport is not IAppRelayTransport relay) throw new NotSupportedException();
            return QueueQuery(relay.GetAppRelayAsync, ref _relayQueryFinished, cancellationToken);
        }
    }
}
