using System.Net;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiCameraTests
{
    private const string HardwareCategory = "CATEG:com.xiaomi.dist.hardware.service:hardware_service:cmd";
    private const string PhoneId = "00112233445566778899aabbccddeeff";
    private const string HardwareId = "phone-rear-camera";

    [TestMethod]
    public async Task OpenUsesReferenceRpcSequenceAndIgnoresDiagnosticFailReason()
    {
        var phone = IPAddress.Parse("192.0.2.10");
        var channel = new CameraRpcChannel(phone, new { code = 0, mOpenFailReason = 9 });
        var commands = new XiaomiCameraCommands(channel, phone);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        using var stream = await commands.OpenAsync(
            new CameraSelection(CameraLens.Rear), HardwareId, new InlineProgress<CameraProgress>(), timeout.Token);

        CollectionAssert.AreEqual(new[]
        {
            "rpcCamera.querySupportedVersions", "rpcCamera.open", "rpcCamera.configure", "rpcCamera.startPreview"
        }, channel.Methods);
        using var query = JsonDocument.Parse(channel.Sent[0]);
        Assert.AreEqual("rpcCamera.querySupportedVersions", query.RootElement.GetProperty("method").GetString());
        Assert.IsFalse(query.RootElement.TryGetProperty("params", out _));

        using var open = JsonDocument.Parse(channel.Sent[1]);
        var openParameters = open.RootElement.GetProperty("params");
        Assert.AreEqual("rpcCamera.open", open.RootElement.GetProperty("method").GetString());
        Assert.AreEqual(1, openParameters[0].GetInt32());
        Assert.AreEqual(0, openParameters[1].GetInt32());
        Assert.AreEqual(HardwareId, openParameters[2].GetString());
        Assert.AreEqual(1, openParameters[3].GetInt32());
        Assert.AreEqual(JsonValueKind.Null, openParameters[4].ValueKind);
        Assert.IsFalse(openParameters[5].GetProperty("isComposing").GetBoolean());
        Assert.IsFalse(openParameters[5].GetProperty("isSwitchingCamera").GetBoolean());

        using var configure = JsonDocument.Parse(channel.Sent[2]);
        var configureParameters = configure.RootElement.GetProperty("params");
        Assert.AreEqual("rpcCamera.configure", configure.RootElement.GetProperty("method").GetString());
        Assert.AreEqual(1280, configureParameters[4][0].GetProperty("width").GetInt32());
        Assert.AreEqual(720, configureParameters[4][0].GetProperty("height").GetInt32());
        Assert.AreEqual(1280, configureParameters[4][0].GetProperty("origin_width").GetInt32());
        Assert.AreEqual(720, configureParameters[4][0].GetProperty("origin_height").GetInt32());

        using var start = JsonDocument.Parse(channel.Sent[3]);
        var startParameters = start.RootElement.GetProperty("params");
        Assert.AreEqual("rpcCamera.startPreview", start.RootElement.GetProperty("method").GetString());
        Assert.AreEqual(1, startParameters[0].GetInt32());
        Assert.AreEqual(0, startParameters[1].GetInt32());
        Assert.AreEqual(1280, startParameters[2][0].GetProperty("width").GetInt32());
    }

    [TestMethod]
    public async Task OpenRejectsNonZeroResultCodeWithoutConfiguring()
    {
        var phone = IPAddress.Parse("192.0.2.10");
        var channel = new CameraRpcChannel(phone, new { code = -20001 });
        var commands = new XiaomiCameraCommands(channel, phone);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var error = await Assert.ThrowsExactlyAsync<XiaomiCameraRpcException>(() => commands.OpenAsync(
            new CameraSelection(CameraLens.Rear), HardwareId, new InlineProgress<CameraProgress>(), timeout.Token));

        Assert.AreEqual(-20001, error.Code);
        Assert.AreEqual("open", error.Operation);
        CollectionAssert.AreEqual(new[] { "rpcCamera.querySupportedVersions", "rpcCamera.open" }, channel.Methods);
    }

    [TestMethod]
    public async Task RetryableConfigureRejectionClosesReassociatesAndReopensOnce()
    {
        var phone = IPAddress.Parse("192.0.2.10");
        var channel = new ScriptedCameraRpcChannel(
            Success(), Success(), RpcError(-20002), Success(),
            Success(), Success(), Configure(phone), Success(), Success());
        var commands = new XiaomiCameraCommands(channel, phone);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int reassociated = 0;

        using var stream = await commands.OpenWithRetryAsync(
            new CameraSelection(CameraLens.Rear), HardwareId, new InlineProgress<CameraProgress>(),
            token =>
            {
                token.ThrowIfCancellationRequested();
                reassociated++;
                return Task.CompletedTask;
            }, timeout.Token);
        await commands.CloseAsync();

        Assert.AreEqual(1, reassociated);
        CollectionAssert.AreEqual(new[]
        {
            "rpcCamera.querySupportedVersions", "rpcCamera.open", "rpcCamera.configure", "rpcCamera.close",
            "rpcCamera.querySupportedVersions", "rpcCamera.open", "rpcCamera.configure",
            "rpcCamera.startPreview", "rpcCamera.close"
        }, channel.Methods);
    }

    [TestMethod]
    public async Task RetryableOpenRejectionReassociatesWithoutClosingAnUnopenedCamera()
    {
        var phone = IPAddress.Parse("192.0.2.10");
        var channel = new ScriptedCameraRpcChannel(
            Success(), RpcError(-20001),
            Success(), Success(), Configure(phone), Success(), Success());
        var commands = new XiaomiCameraCommands(channel, phone);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int reassociated = 0;

        using var stream = await commands.OpenWithRetryAsync(
            new CameraSelection(CameraLens.Front), HardwareId, new InlineProgress<CameraProgress>(),
            _ =>
            {
                reassociated++;
                return Task.CompletedTask;
            }, timeout.Token);
        await commands.CloseAsync();

        Assert.AreEqual(1, reassociated);
        CollectionAssert.AreEqual(new[]
        {
            "rpcCamera.querySupportedVersions", "rpcCamera.open",
            "rpcCamera.querySupportedVersions", "rpcCamera.open", "rpcCamera.configure",
            "rpcCamera.startPreview", "rpcCamera.close"
        }, channel.Methods);
    }

    [TestMethod]
    public async Task NonRetryableRpcRejectionDoesNotReassociateOrReplayOpen()
    {
        var phone = IPAddress.Parse("192.0.2.10");
        var channel = new ScriptedCameraRpcChannel(Success(), RpcError(-20003));
        var commands = new XiaomiCameraCommands(channel, phone);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int reassociated = 0;

        await Assert.ThrowsExactlyAsync<CameraUnavailableException>(() => commands.OpenWithRetryAsync(
            new CameraSelection(CameraLens.Rear), HardwareId, new InlineProgress<CameraProgress>(),
            _ =>
            {
                reassociated++;
                return Task.CompletedTask;
            }, timeout.Token));

        Assert.AreEqual(0, reassociated);
        CollectionAssert.AreEqual(new[] { "rpcCamera.querySupportedVersions", "rpcCamera.open" }, channel.Methods);
    }

    [TestMethod]
    public async Task CameraOpenRetriesAtMostOnceAfterRetryableRejection()
    {
        var phone = IPAddress.Parse("192.0.2.10");
        var channel = new ScriptedCameraRpcChannel(
            Success(), Success(), RpcError(-20001), Success(),
            Success(), Success(), RpcError(-20002), Success());
        var commands = new XiaomiCameraCommands(channel, phone);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int reassociated = 0;

        await Assert.ThrowsExactlyAsync<CameraUnavailableException>(() => commands.OpenWithRetryAsync(
            new CameraSelection(CameraLens.Rear), HardwareId, new InlineProgress<CameraProgress>(),
            _ =>
            {
                reassociated++;
                return Task.CompletedTask;
            }, timeout.Token));
        await commands.CloseAsync();

        Assert.AreEqual(1, reassociated);
        Assert.AreEqual(2, channel.Methods.Count(method => method == "rpcCamera.open"));
        Assert.AreEqual(2, channel.Methods.Count(method => method == "rpcCamera.close"));
    }

    [TestMethod]
    public async Task CanceledCameraOpenIsNotReplayed()
    {
        var phone = IPAddress.Parse("192.0.2.10");
        var channel = new ScriptedCameraRpcChannel(Success(), Block());
        var commands = new XiaomiCameraCommands(channel, phone);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        int reassociated = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(() => commands.OpenWithRetryAsync(
            new CameraSelection(CameraLens.Rear), HardwareId, new InlineProgress<CameraProgress>(),
            _ =>
            {
                reassociated++;
                return Task.CompletedTask;
            }, timeout.Token));

        Assert.AreEqual(0, reassociated);
        CollectionAssert.AreEqual(new[] { "rpcCamera.querySupportedVersions", "rpcCamera.open" }, channel.Methods);
    }

    [TestMethod]
    public async Task CloseTreatsNoCameraAsAlreadyClosed()
    {
        var phone = IPAddress.Parse("192.0.2.10");
        var channel = new ScriptedCameraRpcChannel(
            Success(), Success(), Configure(phone), Success(), RpcError(-20001));
        var commands = new XiaomiCameraCommands(channel, phone);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        using var stream = await commands.OpenAsync(
            new CameraSelection(CameraLens.Rear), HardwareId, new InlineProgress<CameraProgress>(), timeout.Token);
        await commands.CloseAsync();
        await commands.CloseAsync();

        Assert.AreEqual(1, channel.Methods.Count(method => method == "rpcCamera.close"));
    }

    [TestMethod]
    public async Task HardwareAssociationSkipsSpeakerAndSelectsCamera()
    {
        var devices = new[]
        {
            new CameraHardware
            {
                Id = "phone-speaker", Kind = 4, DeviceId = PhoneId, DeviceType = XiaomiCameraHardware.PhoneType
            },
            new CameraHardware
            {
                Id = HardwareId, Kind = 0, DeviceId = PhoneId, DeviceType = XiaomiCameraHardware.PhoneType
            }
        };
        var channel = new CameraHardwareChannel(devices);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var hardware = new XiaomiCameraHardware("00112233", PhoneId, lifetime);

        var selected = await hardware.AssociateAsync(channel, lifetime.Token);

        Assert.AreEqual(HardwareId, selected);
        Assert.HasCount(2, channel.Sent);
        Assert.AreEqual(3UL, channel.Sent[0].Operation.Action);
        Assert.AreEqual(5UL, channel.Sent[1].Operation.Action);
        Assert.AreEqual(HardwareId, channel.Sent[1].Operation.Devices.Single().Id);
    }

    [TestMethod]
    public async Task HardwareAssociationRejectsAudioOnlyHardware()
    {
        var devices = new[]
        {
            new CameraHardware
            {
                Id = "phone-mic", Kind = 3, DeviceId = PhoneId, DeviceType = XiaomiCameraHardware.PhoneType
            }
        };
        var channel = new CameraHardwareChannel(devices);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var hardware = new XiaomiCameraHardware("00112233", PhoneId, lifetime);

        await Assert.ThrowsExactlyAsync<CameraUnavailableException>(() =>
            hardware.AssociateAsync(channel, lifetime.Token));

        Assert.HasCount(1, channel.Sent);
    }

    [TestMethod]
    public async Task HardwareReassociationResendsSetDefaultForTheSelectedCamera()
    {
        var devices = new[]
        {
            new CameraHardware
            {
                Id = HardwareId, Kind = 0, DeviceId = PhoneId, DeviceType = XiaomiCameraHardware.PhoneType
            }
        };
        var channel = new CameraHardwareChannel(devices);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var hardware = new XiaomiCameraHardware("00112233", PhoneId, lifetime);

        Assert.AreEqual(HardwareId, await hardware.AssociateAsync(channel, lifetime.Token));
        await hardware.ReassociateAsync(channel, lifetime.Token);

        Assert.HasCount(3, channel.Sent);
        Assert.AreEqual(5UL, channel.Sent[2].Operation.Action);
        Assert.AreEqual(HardwareId, channel.Sent[2].Operation.Devices.Single().Id);
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        public void Report(T value) { }
    }

    private static Func<long, object?> Success() => id => new
    {
        jsonrpc = "2.0", id, result = new { code = 0 }
    };

    private static Func<long, object?> Configure(IPAddress phone) => id => new
    {
        jsonrpc = "2.0",
        id,
        result = new
        {
            code = 0,
            ip = phone.ToString(),
            port = 5000,
            encryptKey = Convert.ToBase64String(new byte[16]),
            videoFormat = "video/avc",
            outputStreams = new[] { new { width = 1280, height = 720 } }
        }
    };

    private static Func<long, object?> RpcError(long code) => id => new
    {
        jsonrpc = "2.0", id, error = new { code, message = "test" }
    };

    private static Func<long, object?> Block() => _ => null;

    private sealed class CameraRpcChannel(IPAddress phone, object openResult) : IXiaomiMediaChannel
    {
        private readonly Queue<byte[]> _replies = new();

        internal List<byte[]> Sent { get; } = [];
        internal List<string> Methods { get; } = [];

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, bool waitForAck = true)
        {
            var request = data.ToArray();
            Sent.Add(request);
            using var document = JsonDocument.Parse(request);
            var root = document.RootElement;
            string method = root.GetProperty("method").GetString()!;
            long id = root.GetProperty("id").GetInt64();
            Methods.Add(method);
            object result = method switch
            {
                "rpcCamera.open" => openResult,
                "rpcCamera.configure" => new
                {
                    ip = phone.ToString(),
                    port = 5000,
                    encryptKey = Convert.ToBase64String(new byte[16]),
                    videoFormat = "video/avc",
                    outputStreams = new[] { new { width = 1280, height = 720 } }
                },
                _ => new { }
            };
            _replies.Enqueue(JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result }));
            return Task.CompletedTask;
        }

        public Task<byte[]> ReceiveAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(_replies.Dequeue());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ScriptedCameraRpcChannel(params Func<long, object?>[] replies) : IXiaomiMediaChannel
    {
        private readonly Queue<Func<long, object?>> _replies = new(replies);
        private readonly Queue<byte[]> _packets = new();
        private bool _blocked;

        internal List<string> Methods { get; } = [];

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, bool waitForAck = true)
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            var method = root.GetProperty("method").GetString()!;
            var id = root.GetProperty("id").GetInt64();
            Methods.Add(method);
            var reply = _replies.Dequeue()(id);
            if (reply is null)
            {
                _blocked = true;
                return Task.CompletedTask;
            }
            _packets.Enqueue(JsonSerializer.SerializeToUtf8Bytes(reply));
            return Task.CompletedTask;
        }

        public async Task<byte[]> ReceiveAsync(CancellationToken token)
        {
            if (_packets.TryDequeue(out var packet)) return packet;
            if (_blocked)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException();
            }
            throw new InvalidOperationException("缺少脚本化相机响应。");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CameraHardwareChannel(IReadOnlyList<CameraHardware> devices) : IXiaomiMediaChannel
    {
        private readonly Queue<byte[]> _replies = new();

        internal List<CameraHardwareEnvelope> Sent { get; } = [];

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, bool waitForAck = true)
        {
            var request = CameraHardwareEnvelope.Parser.ParseFrom(data.Span);
            Sent.Add(request);
            var response = new CameraHardwareEnvelope
            {
                Version = 1,
                Sender = PhoneId,
                Category = HardwareCategory,
                MessageType = request.Operation.Action == 3 ? 2UL : 0UL,
                Response = request.Operation.Action == 3 ? 1UL : 0UL,
                Operation = new CameraHardwareOperation
                {
                    Code = 3000011,
                    Action = request.Operation.Action == 3 ? 4UL : 6UL,
                    DeviceType = XiaomiCameraHardware.PhoneType,
                    Service = "HardwareService",
                    Status = request.Operation.Action == 3 ? 0UL : 4UL
                }
            };
            if (request.Operation.Action == 3)
            {
                response.Sequence = request.Sequence;
                response.Operation.Devices.Add(devices);
            }
            _replies.Enqueue(response.ToByteArray());
            return Task.CompletedTask;
        }

        public Task<byte[]> ReceiveAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(_replies.Dequeue());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
