using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

public sealed partial class LyraLoopbackTests
{
    [TestMethod]
    public async Task StandbyCastDeliversNotificationsAndHandsOverASplitFrameWithoutOpeningTheScreen()
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = issuer.CreateAccount(_directory.FullName, receive: true);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token, async (network, slot, initial) =>
        {
            await using var client = await connecting;
            var peer = new NotificationPeer(link, network, slot, pc, phone, initial, token);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var sink = new LoopbackNotificationSink();
            var notifications = client.SyncNotificationsAsync(["test.chat"], sink.OnUpdate, sink.Show, stop.Token);
            await peer.ExpectServicesAsync(enabled: true);
            await peer.ExpectCommandAsync(1, "exc_key");

            const uint full = 0x123456;
            await using var media = await PreparePhoneCastAsync(link, pc, phone, full, token);
            // 同一 SDK 包内有未选择的应用、未知类型 21、损坏的通知和合法的 type 10。
            const string frame = "0A120000000A0D746573742E636861747E2D31323A01";
            await media.SendAsync(Convert.FromHexString(
                "0A120000000A0D746573742E6D61696C7E2D31323A014D" +
                "15120000000A0D746573742E636861747E2D31323A0158" +
                "0A01000000FF" + frame + "41" + frame[..6]), token);
            var first = await sink.Shown.Reader.ReadAsync(token);
            Assert.AreEqual(("test.chat", "A"), (first.PackageName, first.Content));
            Assert.AreEqual("test.chat", (await sink.Subscribed.Task.WaitAsync(token)).Single());

            // 用户点击投屏，沿用备用通道及其读到一半的帧头。拒绝创建桌面，避免启动任何视频连接。
            var screen = client.MirrorScreenAsync(_ => Assert.Fail(), token);
            Assert.AreEqual("0C020000001804", Convert.ToHexString(await media.ReceiveAsync(token)));
            await media.SendAsync(Convert.FromHexString(frame[6..] + "42" + "05020000001807"), token);
            var second = await sink.Shown.Reader.ReadAsync(token);
            Assert.AreEqual(("B", first.Tag), (second.Content, second.Tag));
            await Assert.ThrowsAsync<ScreenLimitException>(() => screen.WaitAsync(token));
            var closed = XiaomiLyraProtocol.DecodeLogical(await ReceiveServiceAsync(link, token));
            Assert.AreEqual(full, closed.Full);
            Assert.IsNotNull(LogicalInner.Parser.ParseFrom(closed.Body.Span).Close);
            await stop.CancelAsync();
            await peer.ExpectServicesAsync(enabled: false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => notifications.WaitAsync(token));
            Assert.IsFalse(sink.Shown.Reader.TryPeek(out _));
        });
    }

    [TestMethod]
    public async Task IncrementalMiLinkSubscriptionsKeepConfirmedAppsOnOneAuthenticatedPcConnection()
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = issuer.CreateAccount(_directory.FullName, receive: true);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token, async (network, slot, initial) =>
        {
            await using var client = await connecting;
            Assert.AreEqual((ulong)XiaomiLyraProtocol.PcDeviceType, initial.DeviceType);
            Assert.IsFalse(initial.Services.Any(s => s.Name is "NotificationTrans" or "notifi_trans" or "assistantA2a"));
            var peer = new NotificationPeer(link, network, slot, pc, phone, initial, token);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var sink = new LoopbackNotificationSink();
            var selections = Channel.CreateUnbounded<IReadOnlyList<string>>();
            var updates = Channel.CreateUnbounded<NotificationSubscription>();
            async Task ExpectConfirmedAsync(int version, params string[] packages)
            {
                var update = await updates.Reader.ReadAsync(token);
                Assert.AreEqual(version, update.SelectionVersion);
                Assert.AreEqual(NotificationPhase.Confirmed, update.Phase);
                CollectionAssert.AreEqual(packages, update.Packages.ToArray());
            }

            string[] requested = ["test.chat", "test.mail", "test.notes"];
            var notifications = client.SyncNotificationsAsync(requested, state => updates.Writer.TryWrite(state),
                sink.Show, stop.Token, selections.Reader);
            await peer.ExpectServicesAsync(enabled: true);
            var key = await peer.ExchangeKeyAsync();
            AssertSubscription(await peer.ExpectCommandAsync(3, "sub"), requested);
            await peer.ReplyToSubscriptionAsync(2, ("test.chat", 1), ("test.mail", 1), ("test.notes", 1));
            await peer.ExpectCommandAsync(4, "query");
            await peer.ReplyToQueryAsync(3, requested);
            await ExpectConfirmedAsync(0, requested);
            await peer.PostAsync(4, "test.chat", "变更前");
            var first = await sink.Shown.Reader.ReadAsync(token);
            Assert.AreEqual(("test.chat", "变更前"), (first.PackageName, first.Content));

            // 写入整份选择，线上只应有一批退订和一批新增，沿用原连接及协商的密钥。
            await selections.Writer.WriteAsync(["test.chat", "test.news", "test.music"], token);
            AssertSubscription(await peer.ExpectCommandAsync(5, "un_sub"), ["test.mail", "test.notes"]);
            AssertSubscription(await peer.ExpectCommandAsync(6, "sub"), ["test.news", "test.music"]);
            await ExpectConfirmedAsync(1, "test.chat");

            // 同一收件箱按序处理。迟到的旧回执和未确认的新增项均不能抢在保留项之前显示。
            await peer.ReplyToSubscriptionAsync(5, ("test.mail", 1));
            await peer.PostAsync(6, "test.mail", "已移除");
            await peer.PostAsync(7, "test.news", "尚未确认");
            var encrypted = Convert.ToBase64String(XiaomiLyraCrypto.Encrypt(key, "等待回执时仍可接收"u8));
            await peer.PostAsync(8, "test.chat", encrypted);
            var retained = await sink.Shown.Reader.ReadAsync(token);
            Assert.AreEqual(("test.chat", first.Tag, "等待回执时仍可接收"),
                (retained.PackageName, retained.Tag, retained.Content));

            await peer.ReplyToSubscriptionAsync(9, ("test.news", 1), ("test.music", 0));
            await peer.ExpectCommandAsync(7, "query");
            await peer.ReplyToQueryAsync(10, "test.chat", "test.notes", "test.news", "test.music");
            await ExpectConfirmedAsync(1, "test.chat", "test.news");
            await peer.PostAsync(11, "test.notes", "查询仍列出旧应用");
            await peer.PostAsync(12, "test.music", "未获逐项授权");
            await peer.PostAsync(13, "test.news", "已新增");
            var added = await sink.Shown.Reader.ReadAsync(token);
            Assert.AreEqual(("test.news", "已新增"), (added.PackageName, added.Content));

            // 移除未获确认的 music 后，授权集合相同，仍须为第二次选择交付新快照。
            string[] remaining = ["test.chat", "test.news"];
            await selections.Writer.WriteAsync(remaining, token);
            AssertSubscription(await peer.ExpectCommandAsync(8, "un_sub"), ["test.music"]);
            await ExpectConfirmedAsync(2, remaining);
            await peer.PostAsync(14, "test.chat", "再次变更后");
            Assert.AreEqual("再次变更后", (await sink.Shown.Reader.ReadAsync(token)).Content);
            await stop.CancelAsync();
            AssertSubscription(await peer.ExpectCommandAsync(9, "un_sub"), remaining);
            await peer.ExpectServicesAsync(enabled: false);
            await Assert.ThrowsAsync<OperationCanceledException>(() => notifications.WaitAsync(token));
            Assert.IsTrue(notifications.IsCanceled);
            Assert.IsFalse(updates.Reader.TryPeek(out _));
            Assert.IsFalse(sink.Shown.Reader.TryPeek(out _));
        });
    }

    [TestMethod]
    public async Task NotificationsAndAssistantReuseTheAuthenticatedClipboardConnection()
    {
        var token = _deadline.Token;
        using var issuer = new AccountTests.OfflineXiaomi();
        var account = new XiaomiAccountService(_directory.FullName, issuer.CreateHandler);
        await account.SignInAsync(_ => Task.CompletedTask, token);
        using var pc = await account.OpenAsync(false, token);
        using var phone = await account.OpenAsync(true, token);
        using var endpoint = Bind();
        var target = new TransferDevice($"{endpoint.LocalEndPoint}/{phone.FullId}", "手机");
        var clipboard = new FakeClipboard();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var direct = new LoopbackNotificationSink();
        var assistant = new LoopbackNotificationSink();
        var sinks = new Queue<LoopbackNotificationSink>([direct, assistant]);
        await using var session = new DeviceSession(target, new XiaomiTransferTransport(account), clipboard, sinks.Dequeue);
        var sync = session.StartClipboardAsync(ready.SetResult);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token, async (network, slot, initial) =>
        {
            await ready.Task.WaitAsync(token);
            Assert.AreEqual((ulong)XiaomiLyraProtocol.PcDeviceType, initial.DeviceType);
            Assert.IsFalse(initial.Services.Any(s => s.Name is "NotificationTrans" or "notifi_trans" or "assistantA2a"));
            var peer = new NotificationPeer(link, network, slot, pc, phone, initial, token);

            string[] requested = ["test.chat", "test.mail"];
            var notifications = session.StartNotificationsAsync(requested, direct.OnUpdate);
            await peer.ExpectServicesAsync(enabled: true);
            var key = await peer.ExchangeKeyAsync();
            AssertSubscription(await peer.ExpectCommandAsync(3, "sub"), requested);

            // 通知按序交给同一收件箱。下方首条可见正文同时验证授权前、拒绝和未申请的包都未显示。
            await peer.PostAsync(2, "test.chat", "尚未授权");
            await peer.ReplyToSubscriptionAsync(3, ("test.mail", 0), ("test.other", 1), ("test.chat", 1));
            await peer.ExpectCommandAsync(4, "query");
            Assert.AreEqual("test.chat", (await direct.Subscribed.Task.WaitAsync(token)).Single());
            await peer.PostAsync(4, "test.mail", "已拒绝");
            await peer.PostAsync(5, "test.other", "未申请");
            var encrypted = Convert.ToBase64String(XiaomiLyraCrypto.Encrypt(key, "加密正文"u8));
            var text = XiaomiClipboardProtocol.EncodeTopic(8, ByteString.CopyFromUtf8("同帧剪贴板"));
            await peer.PostAsync(6, "test.chat", encrypted, clipboard: text);
            var shown = await direct.Shown.Reader.ReadAsync(token);
            Assert.AreEqual(("test.chat", "回环标题", "加密正文"), (shown.PackageName, shown.Title, shown.Content));
            Assert.AreEqual("同帧剪贴板", await clipboard.Changes.Reader.ReadAsync(token));

            var update = Convert.ToBase64String(XiaomiLyraCrypto.Encrypt(key, "已更新"u8));
            await peer.PostLinkAsync(7, "test.mail", "未获授权的 LINK 正文");
            await peer.PostLinkAsync(8, "test.chat", update);
            var next = await direct.Shown.Reader.ReadAsync(token);
            Assert.AreEqual(("test.chat", shown.Tag, "已更新"), (next.PackageName, next.Tag, next.Content));

            // Networking 也可能收到 type 5。非法或明文标记不得中断主连接或投递通知。
            await peer.PostSdkAsync(9, 3, "标记错误");
            await peer.PostSdkAsync(10, 0, "明文通知");
            await peer.PostSdkAsync(11, 1, "有效的通知");
            Assert.AreEqual("有效的通知", (await direct.Shown.Reader.ReadAsync(token)).Content);

            session.StopNotifications();
            AssertSubscription(await peer.ExpectCommandAsync(5, "un_sub"), requested);
            await peer.ExpectServicesAsync(enabled: false);
            Assert.IsNull(await notifications.WaitAsync(token));
            Assert.IsTrue(direct.Shown.Reader.Completion.IsCompletedSuccessfully);
            Assert.IsTrue(clipboard.Listening);
            clipboard.Copy("电脑仍可发送");
            var sent = XiaomiClipboardProtocol.DecodeTopics(await peer.ReceiveAsync(1)).Single();
            Assert.AreEqual("电脑仍可发送", sent.InlineText);

            // 换应用重开，沿用主连接序号。本轮手机通过小爱直接转发，未回复 exc_key。
            var forwarding = session.StartNotificationsAsync(["test.mail"], assistant.OnUpdate);
            var active = await peer.ExpectServicesAsync(enabled: true);
            await peer.ExpectCommandAsync(6, "exc_key");
            await peer.ForwardViaAssistantAsync(active);
            Assert.AreEqual("test.mail", (await assistant.Subscribed.Task.WaitAsync(token)).Single());
            var forwarded = await assistant.Shown.Reader.ReadAsync(token);
            Assert.AreEqual(("test.mail", "转发标题", "转发正文"),
                (forwarded.PackageName, forwarded.Title, forwarded.Content));
            session.StopNotifications();
            await peer.ExpectServicesAsync(enabled: false);
            Assert.IsNull(await forwarding.WaitAsync(token));
            Assert.IsTrue(assistant.Shown.Reader.Completion.IsCompletedSuccessfully);

            Assert.IsTrue(clipboard.Listening);
            await peer.SendAsync(1, XiaomiClipboardProtocol.EncodeTopic(9, ByteString.CopyFromUtf8("手机仍可发送")));
            Assert.AreEqual("手机仍可发送", await clipboard.Changes.Reader.ReadAsync(token));
            session.StopClipboard();
            Assert.IsNull(await sync.WaitAsync(token));
            Assert.IsFalse(clipboard.Listening);
        });
    }

    private static void AssertSubscription(JsonElement command, string[] requested)
    {
        var apps = command.GetProperty("data").GetProperty("app_list").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(requested, apps.Select(app => app.GetProperty("packageName").GetString()).ToArray());
        foreach (var app in apps) Assert.AreEqual(0, app.GetProperty("firstInstallTime").GetInt32());
    }

    private sealed class LoopbackNotificationSink : IPhoneNotificationSink
    {
        public TaskCompletionSource<IReadOnlyList<string>> Subscribed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnUpdate(NotificationSubscription state)
        {
            if (state.Packages.Count > 0) Subscribed.TrySetResult(state.Packages);
        }
        public Channel<PhoneNotification> Shown { get; } = Channel.CreateUnbounded<PhoneNotification>();
        public void Show(PhoneNotification notification) => Shown.Writer.TryWrite(notification);

        public ValueTask DisposeAsync()
        {
            Shown.Writer.Complete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NotificationPeer(XiaomiKcpServerLink link, XiaomiLyraAuth network, byte clientSlot,
        XiaomiLyraAccount pc, XiaomiLyraAccount phone, NetworkDevice initial, CancellationToken token)
    {
        private ulong _version = initial.ServiceVersion;

        public Task SendAsync(byte module, byte[] data) =>
            link.SendAsync(XiaomiLyraProtocol.EncodeNetworkingData(clientSlot, true, network.Encrypt([module, .. data])), token);

        public async Task<byte[]> ReceiveAsync(byte module)
        {
            var (kind, packet) = XiaomiLyraProtocol.Unmesh(await ReceiveServiceAsync(link, token));
            Assert.AreEqual((byte)4, kind);
            Assert.AreEqual(NetworkingSlot, packet[0]);
            var clear = network.Decrypt(packet.AsSpan(1));
            Assert.AreEqual(module, clear[0]);
            return clear[1..];
        }

        public async Task<NetworkDevice> ExpectServicesAsync(bool enabled)
        {
            var update = NetworkingEnvelope.Parser.ParseFrom(await ReceiveAsync(0));
            Assert.AreEqual(1UL, update.Kind);
            Assert.AreEqual(1UL, update.Sync.Version);
            var device = update.Sync.Device;
            Assert.AreEqual(initial.FullId, device.FullId);
            Assert.AreEqual(initial.DeviceType, device.DeviceType);
            Assert.IsTrue(device.ServiceVersion > _version);
            _version = device.ServiceVersion;
            var expected = initial.Services.ToList();
            var actual = device.Services.ToList();
            if (enabled)
            {
                var assistant = actual.Single(service => service.Name == "assistantA2a");
                Assert.AreEqual("com.aios.osbot", assistant.App);
                Assert.AreEqual(1UL, assistant.Status);
                Assert.IsFalse(assistant.Data.IsEmpty);
                actual.Remove(assistant);
                var data = ByteString.CopyFrom(new byte[] { 0x35, 1, 1, 3 });
                expected.AddRange(
                [
                    new() { App = "com.milink.service", Name = "NotificationTrans", Status = 1, Data = data },
                    new() { App = "com.milink.service", Name = "notifi_trans", Status = 1, Data = data },
                    new() { App = "pcmanager", Name = "NotificationTrans", Status = 1, Data = data }
                ]);
            }
            CollectionAssert.AreEquivalent(expected.ToArray(), actual.ToArray());
            return device;
        }

        public async Task<JsonElement> ExpectCommandAsync(byte sequence, string method)
        {
            var frame = await ReceiveAsync(1);
            var raw = MessageCenterNetworkingFrame.Parser.ParseFrom(frame).Body.Raw;
            // 独立检查动态主题头和正文的序号，以及发件人和唯一收件人。
            byte[] prefix =
            [
                0, 0xff, sequence, 34, 0, 2, 12, .. "notifi_trans"u8,
                8, .. Encoding.ASCII.GetBytes(pc.ShortId), 1, 8, .. Encoding.ASCII.GetBytes(phone.ShortId),
                0xfe, (byte)(0x10 | sequence), 0
            ];
            CollectionAssert.AreEqual(prefix, raw.Span[..prefix.Length].ToArray());
            var topic = XiaomiMessageCenter.Decode(frame, pc.ShortId, phone.ShortId).Single();
            var command = JsonSerializer.Deserialize<JsonElement>(topic.Data.Span);
            Assert.AreEqual("noti_trans", command.GetProperty("className").GetString());
            Assert.AreEqual(method, command.GetProperty("methodName").GetString());
            return command;
        }

        private Task PublishAsync(byte sequence, object message, string topic = "notifi_trans", byte[]? clipboard = null)
        {
            var frame = XiaomiMessageCenter.Publish(topic, sequence, phone.ShortId, pc.ShortId,
                JsonSerializer.SerializeToUtf8Bytes(message));
            if (clipboard != null)
            {
                var notification = MessageCenterNetworkingFrame.Parser.ParseFrom(frame).Body.Raw;
                var text = MessageCenterNetworkingFrame.Parser.ParseFrom(clipboard).Body.Raw;
                frame = XiaomiMessageCenter.Wrap([.. notification.Span, .. text.Span[1..]]);
            }
            return SendAsync(1, frame);
        }

        public async Task<byte[]> ExchangeKeyAsync()
        {
            await ExpectCommandAsync(1, "exc_key");
            var key = RandomNumberGenerator.GetBytes(32);
            await PublishAsync(1, new
            {
                className = "key_callback", methodName = "success",
                data = new { result = new { encryptionNumber = 73, encryptionKey = Convert.ToBase64String(key) } }
            });
            var ack = await ExpectCommandAsync(2, "ack_key");
            Assert.AreEqual(73, ack.GetProperty("data").GetProperty("enc_number").GetInt32());
            return key;
        }

        public Task ReplyToSubscriptionAsync(byte sequence, params (string packageName, int resultCode)[] decisions) =>
            PublishAsync(sequence, new
            {
                className = "sub_callback", methodName = "result",
                data = new
                {
                    code = 1,
                    result = decisions.Select(item => new { appInfo = new { item.packageName }, item.resultCode })
                }
            });

        public Task ReplyToQueryAsync(byte sequence, params string[] packages) =>
            PublishAsync(sequence, new
            {
                className = "query_callback", methodName = "result",
                data = new { code = 1, result = packages.Select(packageName => new { packageName }) }
            });

        public Task PostAsync(byte sequence, string packageName, string content, byte[]? clipboard = null) =>
            PublishAsync(sequence, new
            {
                className = "noti_post", methodName = "trans",
                data = new
                {
                    message = new
                    {
                        packageName, notificationId = 17, senderDeviceId = phone.FullId, targetDeviceId = pc.FullId,
                        title = "回环标题", content
                    }
                }
            }, clipboard: clipboard);

        public Task PostSdkAsync(byte sequence, byte marker, string content)
        {
            var message = new { packageName = "test.chat", notificationId = 17, content };
            var frame = XiaomiMessageCenter.Publish(XiaomiMessageCenter.Notifications, sequence,
                phone.ShortId, pc.ShortId, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    className = "noti_post", methodName = "trans", data = new { message }
                }));
            byte[] payload = [1, .. frame];
            if (marker != 0) payload = network.Encrypt(payload);
            return link.SendAsync(XiaomiLyraProtocol.Mesh(5, [clientSlot, marker, .. payload]), token);
        }

        public Task PostLinkAsync(byte sequence, string packageName, string content)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(new
            {
                className = "noti_trans", methodName = "handle",
                data = new { message = new { packageName, notificationId = 17, content } }
            });
            // 独立构造手机发出的 LINK 记录，PC 发布订阅仍使用普通模式。
            Span<byte> length = stackalloc byte[2];
            int size = XiaomiMessageCenter.WriteLength(length, data.Length);
            return SendAsync(1, XiaomiMessageCenter.Wrap([
                1, 0xff, sequence, 34, 0, 2, 12, .. "notifi_trans"u8,
                8, .. Encoding.ASCII.GetBytes(phone.ShortId), 1, 8, .. Encoding.ASCII.GetBytes(pc.ShortId),
                0xfe, (byte)(0x10 | sequence), 1, .. length[..size], .. data
            ]));
        }

        private static string ReadPcSuid(NetworkDevice active)
        {
            var data = active.Services.Single(service => service.Name == "assistantA2a").Data.Span;
            string? suid = null;
            while (!data.IsEmpty)
            {
                Assert.IsTrue(data.Length >= 2 && data[1] <= data.Length - 2);
                if (data[0] == 1)
                {
                    Assert.IsNull(suid);
                    suid = Encoding.UTF8.GetString(data.Slice(2, data[1]));
                }
                data = data[(2 + data[1])..];
            }
            Assert.IsNotNull(suid);
            Assert.IsFalse(string.IsNullOrWhiteSpace(suid));
            return suid;
        }

        public async Task ForwardViaAssistantAsync(NetworkDevice active)
        {
            // 小爱 SUID 的手机类型为 0，独立于 Lyra 服务通告中的手机类型 1。
            const string phoneId = "v1:0:phone_example";
            var pcId = ReadPcSuid(active);
            byte[] phoneAddress = [1, (byte)phoneId.Length, .. Encoding.UTF8.GetBytes(phoneId)];
            var capabilities = new NetworkDevice
            {
                ShortId = phone.ShortId, DeviceType = 1,
                Services =
                {
                    new DeviceService { App = "com.milink.service", Name = "universalClipboard" },
                    new DeviceService
                    {
                        App = "com.miui.voiceassist", Name = "assistantA2a", Status = 1,
                        Data = ByteString.CopyFrom(phoneAddress)
                    }
                }
            };
            Task ForwardAsync(byte sequence, string fromDevice, string packageName, string content) =>
                PublishAsync(sequence, new
                {
                    linkType = "a2a-task", fromDevice, toDevices = new[] { pcId }, mid = $"loopback-{sequence}",
                    envelope = new
                    {
                        jsonrpc = "2.0", method = "rpc/call",
                        @params = new
                        {
                            rpccallMethod = "notif.forward",
                            rpccallParams = new
                            {
                                sourceDeviceId = fromDevice,
                                notification = new { packageName, notificationId = 42, title = "转发标题", content }
                            }
                        }
                    }
                }, "assistantA2a");

            async Task SyncAsync(NetworkDevice snapshot)
            {
                await SendAsync(0, XiaomiLyraProtocol.EncodeNetworkingSync(1, snapshot));
                var reply = NetworkingEnvelope.Parser.ParseFrom(await ReceiveAsync(0));
                Assert.AreEqual(2UL, reply.Kind);
                Assert.AreEqual(0UL, reply.Reply.Status);
                Assert.AreEqual(active, reply.Reply.Device);
            }

            await ForwardAsync(1, phoneId, "test.mail", "尚未声明服务");
            // 先通过完整同步撤销映射。旧变更和带有效地址的下线帧都不能恢复收件。
            var snapshot = capabilities.Clone();
            snapshot.DeviceType = (ulong)phone.DeviceType;
            snapshot.FullId = ByteString.CopyFromUtf8(phone.FullId);
            snapshot.AccountId = ByteString.CopyFromUtf8(phone.AccountId);
            snapshot.ServiceVersion = 10;
            await SyncAsync(snapshot);
            var revoked = snapshot.Clone();
            revoked.ServiceVersion = 11;
            revoked.Services.Single(s => s.Name == "assistantA2a").Status = 0;
            await SyncAsync(revoked);
            var change = new NetworkingDeviceChange { DeviceId = snapshot.FullId, Device = snapshot, ChangeType = 5 };
            await SendAsync(0, new NetworkingEnvelope { Kind = 3, Change = change.ToByteString() }.ToByteArray());
            await ForwardAsync(2, phoneId, "test.mail", "撤销后收到旧快照");
            change.ChangeType = 7;
            snapshot.ServiceVersion = 12;
            await SendAsync(0, new NetworkingEnvelope { Kind = 3, Change = change.ToByteString() }.ToByteArray());
            await ForwardAsync(3, phoneId, "test.mail", "下线帧仍携带地址");

            capabilities.ServiceVersion = 13;
            await SyncAsync(capabilities);
            await ForwardAsync(4, "v1:0:other", "test.mail", "其他手机");
            await ForwardAsync(5, phoneId, "test.chat", "上次的选择");
            await ForwardAsync(6, phoneId, "test.mail", "转发正文");
        }
    }
}
