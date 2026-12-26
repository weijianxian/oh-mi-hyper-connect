using Google.Protobuf;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiCameraRoutingTests
{
    private const string PhoneId = "00112233445566778899aabbccddeeff";
    private const string OtherPhoneId = "ffeeddccbbaa99887766554433221100";
    private const string CameraId = "phone-rear-camera";

    [TestMethod]
    public async Task RepliesDuringSendAssociateAndReleaseOnlyOnce()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var hardware = new XiaomiCameraHardware("aabbccdd", PhoneId, lifetime);
        var routed = new List<bool>();
        await using var channel = new ReverseChannel(hardware, reply =>
        {
            routed.Add(hardware.TryRouteReply(reply));
            routed.Add(hardware.TryRouteReply(reply.Clone()));
        });

        Assert.IsFalse(hardware.TryRouteReply(Reply(4, 1)));
        Assert.AreEqual(CameraId, await hardware.AssociateAsync(channel, lifetime.Token));
        Assert.IsFalse(hardware.TryRouteReply(Reply(6)));
        await hardware.ReleaseAsync(channel);
        await hardware.ReleaseAsync(channel);

        // ReleaseAsync 会捕获清理异常，在外部核对回执和再次释放的行为。
        CollectionAssert.AreEqual(new ulong[] { 3, 5, 7 }, channel.Actions);
        CollectionAssert.AreEqual(new[] { true, false, true, false, true, false }, routed);
        Assert.IsFalse(hardware.TryRouteReply(Reply(8)));
    }

    [TestMethod]
    public async Task MismatchedRepliesLeaveTheExchangeOpenForTheSelectedPhoneAndCamera()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var hardware = new XiaomiCameraHardware("aabbccdd", PhoneId, lifetime);
        var accepted = new List<ulong>();
        await using var channel = new ReverseChannel(hardware, reply =>
        {
            var otherSender = reply.Clone();
            otherSender.Sender = OtherPhoneId;
            Assert.IsFalse(hardware.TryRouteReply(otherSender));
            if (reply.Operation.Action == 4)
            {
                Assert.IsFalse(hardware.TryRouteReply(Reply(6)));
                Assert.IsFalse(hardware.TryRouteReply(Reply(4, reply.Sequence + 1)));
            }
            else
            {
                var otherPhone = reply.Clone();
                otherPhone.Operation.Devices[0].DeviceId = OtherPhoneId;
                Assert.IsFalse(hardware.TryRouteReply(otherPhone));
                var otherCamera = reply.Clone();
                otherCamera.Operation.Devices[0].Id = "phone-front-camera";
                Assert.IsFalse(hardware.TryRouteReply(otherCamera));
            }
            Assert.IsTrue(hardware.TryRouteReply(reply));
            accepted.Add(reply.Operation.Action);
        });

        Assert.AreEqual(CameraId, await hardware.AssociateAsync(channel, lifetime.Token));
        await hardware.ReleaseAsync(channel);

        CollectionAssert.AreEqual(new ulong[] { 4, 6, 8 }, accepted);
    }

    [TestMethod]
    public async Task RoutedBindReplyCancelsThePendingDirectRead()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var hardware = new XiaomiCameraHardware("aabbccdd", PhoneId, lifetime);
        await using var channel = new ReverseChannel(hardware, reply =>
        {
            if (reply.Operation.Action == 4) Assert.IsTrue(hardware.TryRouteReply(reply));
        });

        var association = hardware.AssociateAsync(channel, lifetime.Token);
        var readToken = await channel.ReadStarted.Task.WaitAsync(lifetime.Token);
        Assert.IsTrue(hardware.TryRouteReply(Reply(6)));

        Assert.AreEqual(CameraId, await association.WaitAsync(lifetime.Token));
        Assert.IsTrue(readToken.IsCancellationRequested);
        CollectionAssert.AreEqual(new ulong[] { 3, 5 }, channel.Actions);
    }

    [TestMethod]
    public async Task QueryTimeoutRetriesWithTheSameSequenceAndAcceptsTheRoutedReply()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var hardware = new XiaomiCameraHardware("aabbccdd", PhoneId, lifetime);
        var sequences = new List<ulong>();
        await using var channel = new ReverseChannel(hardware, reply =>
        {
            if (reply.Operation.Action == 4)
            {
                sequences.Add(reply.Sequence);
                if (sequences.Count == 1) return;
            }
            Assert.IsTrue(hardware.TryRouteReply(reply));
        });

        Assert.AreEqual(CameraId, await hardware.AssociateAsync(channel, lifetime.Token));

        CollectionAssert.AreEqual(new ulong[] { 3, 3, 5 }, channel.Actions);
        CollectionAssert.AreEqual(new ulong[] { 1, 1 }, sequences);
    }

    [TestMethod]
    public async Task CancelledQueryRejectsLateRepliesAndReleasesThePendingExchange()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var hardware = new XiaomiCameraHardware("aabbccdd", PhoneId, lifetime);
        await using var silent = new ReverseChannel(hardware, _ => { });

        var association = hardware.AssociateAsync(silent, request.Token);
        await silent.ReadStarted.Task.WaitAsync(lifetime.Token);
        await request.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => association.WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.IsFalse(hardware.TryRouteReply(Reply(4, 1)));
        CollectionAssert.AreEqual(new ulong[] { 3 }, silent.Actions);
        await using var next = new ReverseChannel(hardware, reply => Assert.IsTrue(hardware.TryRouteReply(reply)));
        Assert.AreEqual(CameraId, await hardware.AssociateAsync(next, lifetime.Token));
        CollectionAssert.AreEqual(new ulong[] { 3, 5 }, next.Actions);
    }

    private static CameraHardwareEnvelope Reply(ulong action, ulong sequence = 0)
    {
        var reply = new CameraHardwareEnvelope
        {
            Version = 1,
            Sender = PhoneId[..8],
            Category = "CATEG:com.xiaomi.dist.hardware.service:hardware_service:cmd",
            MessageType = action == 4 ? 2UL : 0UL,
            Operation = new CameraHardwareOperation
            {
                Code = 4000011,
                Action = action,
                DeviceType = XiaomiCameraHardware.PhoneType,
                Service = "HardwareService",
                Count = 1,
                Devices = { new CameraHardware { Id = CameraId, Kind = 0, DeviceId = PhoneId, DeviceType = 1 } }
            }
        };
        if (action == 4)
        {
            reply.Sequence = sequence;
            reply.Response = 1;
        }
        else reply.Operation.Status = 4;
        return reply;
    }

    private sealed class ReverseChannel(XiaomiCameraHardware hardware, Action<CameraHardwareEnvelope> onReply)
        : IXiaomiMediaChannel
    {
        private readonly TaskCompletionSource<byte[]> _direct = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<CancellationToken> ReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<ulong> Actions { get; } = [];

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, bool waitForAck = true)
        {
            token.ThrowIfCancellationRequested();
            var request = CameraHardwareEnvelope.Parser.ParseFrom(data.Span);
            Actions.Add(request.Operation.Action);
            var reply = Reply(request.Operation.Action + 1, request.Sequence);
            onReply(hardware.Parse(reply.ToByteArray()) ?? throw new InvalidDataException());
            return Task.CompletedTask;
        }

        public Task<byte[]> ReceiveAsync(CancellationToken token)
        {
            ReadStarted.TrySetResult(token);
            return _direct.Task.WaitAsync(token);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
