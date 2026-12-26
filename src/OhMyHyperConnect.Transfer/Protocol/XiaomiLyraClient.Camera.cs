using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    sealed partial class ServiceChannel
    {
        internal CancellationToken CameraClosed => logical.Closed;
        internal XiaomiLogical CameraLogical => logical;
    }

    // 查询重试、反向回执和预览停止都会结束当前等待。KCP 只允许一个读取者，
    // 所以各阶段串行接手同一次在途读取，直到硬件通道关闭才取消底层读取。
    private sealed class CameraHardwareChannel(IXiaomiMediaChannel channel) : IXiaomiMediaChannel
    {
        private readonly CancellationTokenSource _stop = new();
        private Task<byte[]>? _pendingRead;

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, bool waitForAck = true) =>
            channel.SendAsync(data, token, waitForAck);

        public async Task<byte[]> ReceiveAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _pendingRead ??= channel.ReceiveAsync(_stop.Token);
            var packet = await _pendingRead.WaitAsync(token);
            _pendingRead = null;
            return packet;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync();
                if (_pendingRead is Task pending)
                    await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally
            {
                _stop.Dispose();
                await channel.DisposeAsync();
            }
        }
    }

    internal Task PreviewCameraAsync(TransferDevice device, ChannelReader<CameraLens> switches,
        IProgress<CameraProgress> progress, Action<CameraLens, CameraFrame> display, CancellationToken token) =>
        PreviewCameraAsync(device, async ct => new CameraSelection(await switches.ReadAsync(ct)),
            progress, (selection, frame) => display(selection.Lens, frame), token);

    internal async Task PreviewCameraAsync(TransferDevice device,
        Func<CancellationToken, ValueTask<CameraSelection>> readSwitch, IProgress<CameraProgress> progress,
        Action<CameraSelection, CameraFrame> display, CancellationToken token,
        Func<CameraSelection, bool>? needsKeyFrame = null)
    {
        token.ThrowIfCancellationRequested();
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || _networking.Closed.IsCancellationRequested ||
            _peerType != XiaomiCameraHardware.PhoneType ||
            PeerFullId == _account.FullId || device.Id != $"{_endpoint}/{PeerFullId}" ||
            device.StableId != device.Id && device.StableId != PeerFullId)
            throw new TransferDeviceUnavailableException();

        // 用户停止时先退出预览。已认证的硬件通道还要接收解绑回执，断线或撤权则立即停止。
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Disconnected);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var links = new CameraLinks(new XiaomiCameraHardware(_account.ShortId, PeerFullId, lifetime),
            lifetime, setup.Token);
        lock (_channelsGate)
        {
            if (_cameraLinks != null) throw new CameraUnavailableException("这台手机的相机正在使用中。");
            _cameraLinks = links;
            if (_cameraAvailable) links.Available.TrySetResult();
        }
        try
        {
            // 只在用户打开可见窗口后发布反向服务。收到对端能力快照前不申请硬件。
            setup.CancelAfter(TimeSpan.FromSeconds(60));
            MediaTrace.Log.Packet($"Camera preview start servicesReady={links.Available.Task.IsCompletedSuccessfully}");
            await AdvertiseCameraAsync(true, setup.Token);
            try { await links.Available.Task.WaitAsync(TimeSpan.FromSeconds(5), setup.Token); }
            catch (TimeoutException)
            {
                throw new CameraUnavailableException("手机未开启相机共享，请检查互联互通设置。");
            }

            var metadata = (ServiceChannel)await OpenMediaAsync(XiaomiCameraHardware.MetadataService,
                XiaomiLyraProtocol.PairTrust, [], setup.Token);
            await using var hardware = new CameraHardwareChannel(metadata);
            using var sdkStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, metadata.CameraClosed);
            using var association = CancellationTokenSource.CreateLinkedTokenSource(setup.Token, sdkStop.Token);
            // 手机在确认硬件关联之前就可以通过 SDK 发来查询或撤销请求。
            var sdk = MonitorCameraSdkAsync(links, metadata, sdkStop.Token, incoming: false);
            Task monitoring = Task.CompletedTask;
            CancellationTokenSource? hardwareRead = null;
            async Task ReassociateHardwareAsync(CancellationToken reassociateToken)
            {
                if (hardwareRead is not null)
                {
                    var previous = hardwareRead;
                    await previous.CancelAsync();
                    await monitoring.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    previous.Dispose();
                    hardwareRead = null;
                }
                association.Token.ThrowIfCancellationRequested();
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                        association.Token, reassociateToken);
                    deadline.CancelAfter(TimeSpan.FromSeconds(10));
                    await links.Hardware.ReassociateAsync(hardware, deadline.Token);
                }
                finally
                {
                    if (!association.IsCancellationRequested && !reassociateToken.IsCancellationRequested)
                    {
                        hardwareRead = CancellationTokenSource.CreateLinkedTokenSource(association.Token);
                        monitoring = MonitorCameraHardwareAsync(links, hardware, hardwareRead.Token);
                    }
                }
            }
            try
            {
                var hardwareId = await links.Hardware.AssociateAsync(hardware, association.Token);
                association.Token.ThrowIfCancellationRequested();
                hardwareRead = CancellationTokenSource.CreateLinkedTokenSource(association.Token);
                monitoring = MonitorCameraHardwareAsync(links, hardware, hardwareRead.Token);
                await using var channel = await OpenMediaAsync(XiaomiCameraHardware.CommandService,
                    XiaomiLyraProtocol.PairTrust, "{\"serviceVersion\":\"\"}"u8.ToArray(), association.Token);
                setup.CancelAfter(Timeout.InfiniteTimeSpan);
                using var preview = CancellationTokenSource.CreateLinkedTokenSource(association.Token,
                    ((ServiceChannel)channel).CameraClosed);
                var commands = new XiaomiCameraCommands(channel, _endpoint.Address);
                await RunCameraAsync(commands, hardwareId, ReassociateHardwareAsync, readSwitch, progress,
                    display, preview.Token, needsKeyFrame);
            }
            finally
            {
                try
                {
                    // 交还正向 KCP 的读取权，保留 SDK 和反向 KCP，直到收到动作 8 或解绑超时。
                    await setup.CancelAsync();
                    await monitoring.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    hardwareRead?.Dispose();
                    await links.Hardware.ReleaseAsync(hardware);
                }
                finally
                {
                    await sdkStop.CancelAsync();
                    await sdk.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new CameraUnavailableException("手机已停止共享相机。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new CameraUnavailableException("相机通道已关闭或连接超时，请检查手机后重试。");
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            MediaTrace.Log.Packet($"Camera failed {error.GetType().Name} hr=0x{error.HResult:X8}");
            throw;
        }
        finally
        {
            lock (_channelsGate) links.Closing = true;
            await lifetime.CancelAsync();
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await AdvertiseCameraAsync(false, shutdown.Token); }
            catch (Exception) { /* 断线时仍须释放本次预览的所有通道。 */ }
            await Task.WhenAll(links.Metadata, links.Peer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (_channelsGate) _cameraLinks = null;
        }
    }

    private static async Task MonitorCameraHardwareAsync(CameraLinks links, IXiaomiMediaChannel channel,
        CancellationToken token)
    {
        try { await links.Hardware.ServeAsync(channel, token); }
        finally
        {
            if (!token.IsCancellationRequested) await links.Lifetime.CancelAsync();
        }
    }

    private async Task RunCameraAsync(XiaomiCameraCommands commands, string hardwareId,
        Func<CancellationToken, Task> reassociateHardware,
        Func<CancellationToken, ValueTask<CameraSelection>> readSwitch, IProgress<CameraProgress> progress,
        Action<CameraSelection, CameraFrame> display, CancellationToken token,
        Func<CameraSelection, bool>? needsKeyFrame)
    {
        var selection = new CameraSelection(CameraLens.Rear);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(token);
                opening.CancelAfter(TimeSpan.FromSeconds(60));
                using var stream = await commands.OpenWithRetryAsync(selection, hardwareId, progress,
                    reassociateHardware, opening.Token);
                using var playing = CancellationTokenSource.CreateLinkedTokenSource(token);
                var media = stream.PlayAsync(_localIp, _endpoint.Address, selection, display, playing.Token, needsKeyFrame);
                var change = readSwitch(playing.Token).AsTask();
                try
                {
                    await Task.WhenAny(media, change);
                    if (media.IsCompleted)
                    {
                        await media;
                        return;
                    }
                    selection = await change;
                }
                finally
                {
                    await playing.CancelAsync();
                    await Task.WhenAll(media, change).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            finally
            {
                // 只有旧 WFD 已退出、手机确认关闭后才可继续处理下一个用户选择。
                await commands.CloseAsync();
            }
        }
    }
}
