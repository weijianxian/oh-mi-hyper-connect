using System.Threading.Channels;
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

// 协议依据 HyperClix 37d8b46 的 features/camera/association 与 messages/camera。
// 每次可见预览只选择手机返回的首个硬件，切换镜头沿用同一条关联。
internal sealed class XiaomiCameraHardware(string localId, string phoneId, CancellationTokenSource lifetime)
{
    internal const string MetadataService = "com.milink.service:distributedHardware";
    internal const string CommandService = "com.milink.service:cameraCommand";
    internal const string PeerService = "com.milink.service:cameraP2P";
    internal const int PhoneType = 1;

    private const string Category = "CATEG:com.xiaomi.dist.hardware.service:hardware_service:cmd";
    private const string Service = "HardwareService";
    // HardwareMetaData.Packet 字段 1 是发送端的 DHS 版本，手机可通告较新的版本。
    private const ulong LocalDhsVersion = 3000011;
    internal const int MaxMessageBytes = 1024 * 1024;
    private volatile CameraHardware? _selected;
    private PendingReply? _pending;

    private sealed record PendingReply(ulong Action, ulong Sequence)
    {
        internal TaskCompletionSource<CameraHardwareEnvelope> Received { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private CameraHardwareEnvelope Message(ulong action) => new()
    {
        Version = 1,
        Sender = localId,
        TimestampMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Category = Category,
        MessageType = 0,
        Operation = new CameraHardwareOperation
        {
            Code = LocalDhsVersion, Action = action, DeviceType = XiaomiLyraProtocol.PcDeviceType, Service = Service
        }
    };

    private bool IsPhone(string id) => id.Length == 0 ||
        id.Equals(phoneId, StringComparison.OrdinalIgnoreCase) ||
        id.Equals(phoneId[..8], StringComparison.OrdinalIgnoreCase);

    internal CameraHardwareEnvelope? Parse(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxMessageBytes) throw new InvalidDataException();
        var message = CameraHardwareEnvelope.Parser.ParseFrom(bytes);
        if (message.Category != Category || message.Operation is not { } body) return null;
        if (!MatchesPeer(message))
            throw new InvalidDataException("相机硬件响应与当前连接不匹配。");
        MediaTrace.Log.Packet($"Hardware <- bytes={bytes.Length} version={body.Code} action={body.Action} response={message.Response} status={body.Status} devices={body.Devices.Count}");
        return message;
    }

    private bool MatchesPeer(CameraHardwareEnvelope message) =>
        message.Category == Category && message.Operation is { } body && IsPhone(message.Sender) &&
        (!body.HasCode || body.Code is LocalDhsVersion or 4000011) &&
        (!body.HasService || body.Service == Service) && body.DeviceType is 0 or PhoneType;

    private bool MatchesSelection(CameraHardwareEnvelope message) =>
        message.Operation.Devices.All(item => IsPhone(item.DeviceId) &&
            item.DeviceType is 0 or PhoneType && (item.Id.Length == 0 || item.Id == _selected?.Id));

    // 部分手机把响应交给自己建立的反向通道或 SDK。它们和出站 KCP 共用本次预览的
    // 单个在途请求。只在动作及序号匹配时交付一次，下一次请求不继承未匹配的包。
    internal bool TryRouteReply(CameraHardwareEnvelope message)
    {
        var pending = Volatile.Read(ref _pending);
        if (pending == null || !MatchesPeer(message) || message.Operation.Action != pending.Action) return false;
        if (pending.Action == 4)
        {
            if (message.HasSequence && message.Sequence != pending.Sequence) return false;
        }
        else if (!MatchesSelection(message)) return false;
        return pending.Received.TrySetResult(message);
    }

    internal async Task<string> AssociateAsync(IXiaomiMediaChannel channel, CancellationToken token)
    {
        var query = Message(3);
        query.MessageType = 1;
        query.Sequence = 1;
        var response = await ExchangeAsync(channel, query, 4, token);
        if (response.Response != 1)
            throw new CameraUnavailableException("手机没有提供可用的相机，请检查互联互通设置。");
        var hardware = response.Operation.Devices.FirstOrDefault(item =>
        {
            if (item.Kind is 3 or 4 || string.IsNullOrWhiteSpace(item.Id) ||
                item.Id.Length > 512 || item.Id.Any(char.IsControl)) return false;
            string deviceId = item.DeviceId.Length == 0 ? response.Sender : item.DeviceId;
            ulong deviceType = item.DeviceType == 0 ? response.Operation.DeviceType : item.DeviceType;
            return IsPhone(deviceId) && deviceType is 0 or PhoneType;
        }) ?? throw new CameraUnavailableException("手机没有提供可用的相机，请检查互联互通设置。");

        if (hardware.DeviceId.Length == 0 && response.Sender.Length != 0) hardware.DeviceId = response.Sender;
        if (hardware.DeviceType == 0) hardware.DeviceType = response.Operation.DeviceType;
        if (!hardware.HasKind) hardware.Kind = 0;
        _selected = hardware;
        await BindAsync(channel, hardware, token);
        return hardware.Id;
    }

    internal async Task ReassociateAsync(IXiaomiMediaChannel channel, CancellationToken token)
    {
        if (_selected is not { } hardware)
            throw new CameraUnavailableException("相机硬件连接已失效，请重新打开预览。");
        await BindAsync(channel, hardware, token);
    }

    private async Task BindAsync(IXiaomiMediaChannel channel, CameraHardware hardware, CancellationToken token)
    {
        var bind = Message(5);
        bind.Operation.Mode = 1;
        bind.Operation.Count = 1;
        bind.Operation.Devices.Add(hardware);
        var reply = await ExchangeAsync(channel, bind, 6, token);
        if (reply.Operation.Status is not (4 or 5))
        {
            _selected = null;
            throw new CameraUnavailableException("手机未同意连接相机，请在手机上检查权限。");
        }
    }

    internal async Task ReleaseAsync(IXiaomiMediaChannel channel)
    {
        if (_selected is not { } hardware) return;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var release = Message(7);
        release.Operation.Count = 1;
        release.Operation.Devices.Add(hardware);
        try
        {
            var reply = await ExchangeAsync(channel, release, 8, cleanup.Token);
            if (reply.Operation.Status is not (4 or 6)) return;
            _selected = null;
        }
        catch (Exception) { /* 关联通道随本次预览释放。 */ }
    }

    private async Task<CameraHardwareEnvelope> ExchangeAsync(IXiaomiMediaChannel channel,
        CameraHardwareEnvelope request, ulong expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pending = new PendingReply(expected, request.Sequence);
        if (Interlocked.CompareExchange(ref _pending, pending, null) != null)
            throw new InvalidOperationException("相机硬件请求仍在进行。");
        try { return await ExchangeAsync(channel, request, pending, token); }
        finally { Interlocked.Exchange(ref _pending, null); }
    }

    private async Task<CameraHardwareEnvelope> ExchangeAsync(IXiaomiMediaChannel channel,
        CameraHardwareEnvelope request, PendingReply pending, CancellationToken token)
    {
        var expected = pending.Action;
        byte[] data = request.ToByteArray();
        MediaTrace.Log.Packet($"Hardware -> action={request.Operation.Action} bytes={data.Length}");
        await channel.SendAsync(data, token);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // 手机可能在 SDK 就绪后才完成枚举。只重发只读查询，保持请求序号不变。
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (expected == 4) read.CancelAfter(TimeSpan.FromMilliseconds(1500));
            CameraHardwareEnvelope? reply;
            try { reply = await ReceiveReplyAsync(channel, pending.Received.Task, read); }
            catch (OperationCanceledException) when (read.IsCancellationRequested && !token.IsCancellationRequested)
            {
                if (pending.Received.Task.IsCompleted) continue;
                MediaTrace.Log.Packet("Hardware -> retry query");
                await channel.SendAsync(data, token);
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (reply == null) continue;
            if (reply.Operation.Action is 3 or 7)
            {
                await HandleRequestAsync(channel, reply, token);
                if (_selected == null && expected == 6)
                    throw new CameraUnavailableException("手机已停止共享相机。");
                continue;
            }
            if (reply.Operation.Action != expected) continue;
            if (expected == 4 && reply.HasSequence && reply.Sequence != request.Sequence) continue;
            if (expected != 4 && !MatchesSelection(reply))
                throw new InvalidDataException("手机确认的相机与本次选择不匹配。");
            return reply;
        }
    }

    private async Task<CameraHardwareEnvelope?> ReceiveReplyAsync(IXiaomiMediaChannel channel,
        Task<CameraHardwareEnvelope> routed, CancellationTokenSource read)
    {
        if (routed.IsCompleted) return await routed;
        var direct = channel.ReceiveAsync(read.Token);
        if (await Task.WhenAny(direct, routed) == routed) await read.CancelAsync();
        // 先等本次读取完全结束。刚好同时到达的撤权请求也要交给原处理循环。
        try { return Parse(await direct); }
        catch (OperationCanceledException) when (routed.IsCompleted) { return await routed; }
    }

    internal async Task ServeAsync(IXiaomiMediaChannel channel, CancellationToken token,
        ChannelReader<CameraHardwareEnvelope>? requests = null)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var request = requests == null ? Parse(await channel.ReceiveAsync(token)) : await requests.ReadAsync(token);
            if (request == null) continue;
            if (request.Operation.Action is 4 or 6 or 8)
            {
                bool matched = TryRouteReply(request);
                MediaTrace.Log.Packet($"Hardware reverse action={request.Operation.Action} matched={matched}");
            }
            else await HandleRequestAsync(channel, request, token);
        }
    }

    private async Task HandleRequestAsync(IXiaomiMediaChannel channel, CameraHardwareEnvelope request,
        CancellationToken token)
    {
        if (request.Operation.Action == 3)
        {
            // 电脑只接收预览，反向硬件查询返回空清单。
            var response = Message(4);
            if (request.Sequence != 0) response.Sequence = request.Sequence;
            response.MessageType = 2;
            response.Response = 1;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await channel.SendAsync(response.ToByteArray(), timeout.Token);
            return;
        }

        // 关联过程中或播放时均可能收到 RESET_DEFAULT，只确认本次选中的硬件。
        if (request.Operation.Action != 7 || _selected is not { } selected ||
            request.Operation.Devices.Count != 1) return;
        var removed = request.Operation.Devices[0];
        if (!IsPhone(removed.DeviceId) || removed.Id != selected.Id) return;
        _selected = null;
        await lifetime.CancelAsync();
        var reply = Message(8);
        reply.Operation.Devices.Add(removed);
        reply.Operation.Count = 1;
        reply.Operation.Status = 4;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await channel.SendAsync(reply.ToByteArray(), cleanup.Token);
    }
}
