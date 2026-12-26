using System.Text;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    // 每次开启重新分配收件箱，每条入站通道还须单独通过加密服务请求的校验。
    private sealed class LocalRingInbox(TransferDevice device, CancellationTokenSource lifetime,
        Func<ILocalRingChannel, CancellationToken, Task> serve)
    {
        internal TransferDevice Device { get; } = device;
        internal CancellationTokenSource Lifetime { get; } = lifetime;
        internal Func<ILocalRingChannel, CancellationToken, Task> Serve { get; } = serve;
        internal XiaomiLogical? Incoming { get; set; }
        internal bool Authorized { get; set; }
        internal Task Work { get; set; } = Task.CompletedTask;
    }

    private LocalRingInbox? _localRingInbox;
    private bool _localRingAvailable;

    // UpdatePowerCapability 已核对同一份加密快照中的设备标识、服务名、数据和可用状态。
    private void UpdateLocalRingCapability(NetworkDevice device)
    {
        LocalRingInbox? revoked;
        lock (_channelsGate)
        {
            _localRingAvailable = _powerAvailable &&
                (!device.HasDeviceType || device.DeviceType == (ulong)_peerType) &&
                (device.AccountId.IsEmpty || Ascii.EqualsIgnoreCase(device.AccountId.Span, _account.AccountId));
            if (_localRingAvailable) return;
            revoked = _localRingInbox;
        }
        // 快速重新通告也不能恢复旧通道上的查找权限。
        try { revoked?.Lifetime.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private bool MatchesLocalRingPeer(TransferDevice device) =>
        !_publishReceive && _account.DeviceType == XiaomiLyraProtocol.PcDeviceType &&
        _peerType is 1 or 2 && !_lifecycle.IsCancellationRequested &&
        _networking is { Phase: 3, Auth.Complete: true } && !_networking.Closed.IsCancellationRequested &&
        PeerFullId != _account.FullId && device.Id == $"{_endpoint}/{PeerFullId}" &&
        (device.StableId == PeerFullId || device.StableId == device.Id);

    internal async Task ListenForLocalRingAsync(TransferDevice device, Action ready,
        Func<ILocalRingChannel, CancellationToken, Task> serve, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _lifecycle.Token);
        var inbox = new LocalRingInbox(device, lifetime, serve);
        lock (_channelsGate)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (!MatchesLocalRingPeer(device)) throw new TransferDeviceUnavailableException();
            if (!_localRingAvailable || !XiaomiDevicePowerProtocol.IsAdvertised(_ownDevice, _account.FullId))
                throw new NotSupportedException();
            if (_localRingInbox != null) throw new InvalidOperationException("已在等待这台设备的查找请求。");
            _localRingInbox = inbox;
        }
        try
        {
            ready();
            await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_lifecycle.IsCancellationRequested)
        {
            throw new NotSupportedException("手机已关闭共享服务。");
        }
        finally
        {
            lock (_channelsGate)
                if (_localRingInbox == inbox) _localRingInbox = null;
            await lifetime.CancelAsync().ConfigureAwait(false);
            await inbox.Work.ConfigureAwait(false);
        }
    }

    private void TryAcceptIncomingLocalRing(LogicalDecoded frame, LogicalSync sync)
    {
        if (frame.Encrypted || frame.Full == 0 || frame.Local == 0 ||
            sync.Service != XiaomiLyraProtocol.SharedChannelService || sync.Trust != XiaomiLyraProtocol.SharedChannelTrust)
            return;

        lock (_channelsGate)
        {
            if (_localRingInbox is not { } inbox || !inbox.Work.IsCompleted ||
                inbox.Lifetime.IsCancellationRequested || !_localRingAvailable || !MatchesLocalRingPeer(inbox.Device))
                return;
            var incoming = RegisterIncoming(frame, sync);
            if (incoming == null) return;
            inbox.Incoming = incoming;
            inbox.Authorized = false;
            inbox.Work = Task.Run(() => ServeLocalRingAsync(inbox, incoming, sync));
        }
    }

    // 在 AcceptIncomingServiceAsync 发送成功回执前调用，覆盖独立请求和认证私有数据中的请求。
    private void AuthorizeLocalRingService(XiaomiLogical logical, ServiceRequest request)
    {
        lock (_channelsGate)
        {
            if (_localRingInbox is not { } inbox || !IsCurrentLocalRing(inbox, logical) ||
                request.Service != XiaomiLyraProtocol.SharedChannelService ||
                request.Trust != XiaomiLyraProtocol.SharedChannelTrust)
                throw new InvalidDataException("查找电脑的设备身份或共享服务不匹配。");
            inbox.Authorized = true;
        }
    }

    private bool IsCurrentLocalRing(LocalRingInbox inbox, XiaomiLogical logical) =>
        _localRingInbox == inbox && inbox.Incoming == logical && !inbox.Lifetime.IsCancellationRequested &&
        _localRingAvailable && MatchesLocalRingPeer(inbox.Device) &&
        _logicals.GetValueOrDefault(logical.Full) == logical && !logical.Closed.IsCancellationRequested &&
        logical.Remote != 0 && logical.Service == XiaomiLyraProtocol.SharedChannelService &&
        logical.Trust == XiaomiLyraProtocol.SharedChannelTrust &&
        logical.Auth is { Complete: true } auth && auth.PeerFullId == PeerFullId;

    private async Task ServeLocalRingAsync(LocalRingInbox inbox, XiaomiLogical logical, LogicalSync sync)
    {
        void Validate()
        {
            lock (_channelsGate)
                if (!inbox.Authorized || logical.Phase != 3 || !IsCurrentLocalRing(inbox, logical))
                    throw new IOException("查找电脑的通道已失效。");
        }

        try
        {
            await using var media = await AcceptMediaAsync(logical, sync, inbox.Lifetime.Token).ConfigureAwait(false);
            using var closed = CancellationTokenSource.CreateLinkedTokenSource(inbox.Lifetime.Token, logical.Closed);
            Validate();
            var channel = new XiaomiLocalRingProtocol(media, _account.Uid, Validate);
            await inbox.Serve(channel, closed.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 手机可单独撤回入站请求。该通道已停止播放并清理，继续等待新的认证请求。
        }
        finally
        {
            lock (_channelsGate)
            {
                inbox.Authorized = false;
                inbox.Incoming = null;
            }
        }
    }
}
