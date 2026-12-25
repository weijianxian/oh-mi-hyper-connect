using System.Buffers.Binary;
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiRecentAppsProtocolTests
{
    private const string Query = "48020000001001";
    private const string EmptyResponse = "48020000001002";

    [TestMethod]
    public async Task SkipsOneExactQueryEchoAcrossAllPacketBoundaries()
    {
        // app_info[0].package_name = org.demo，action = 2。
        var wire = Convert.FromHexString(Query + "480E0000001A0A0A086F72672E64656D6F1002");
        for (int split = 0; split < wire.Length; split++)
        {
            byte[][] packets = split == 0 ? [wire.ToArray()] : [wire[..split], wire[split..]];
            await using var channel = new ResponseChannel(packets);
            var apps = await XiaomiRecentAppsProtocol.ReadAsync(channel, default);
            Assert.AreEqual(new RecentPhoneApp("org.demo", "org.demo"), apps.Single());
            Assert.IsTrue(packets.All(packet => packet.All(value => value == 0)));
        }
    }

    [TestMethod]
    [DataRow("480200000010")] // 回显未收齐
    [DataRow(Query + "480200000010")] // 应答未收齐
    public async Task TruncatedEchoOrResponseIsAnIncompleteStream(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        await using var channel = new ResponseChannel(bytes);
        await Assert.ThrowsAsync<EndOfStreamException>(() => XiaomiRecentAppsProtocol.ReadAsync(channel, default));
        Assert.IsTrue(bytes.All(value => value == 0));
    }

    [TestMethod]
    public async Task KeepsFirstValidPackageAndItsOriginalLabel()
    {
        var data = new RecentAppsData();
        void Add(string package, string label, int format = 0)
        {
            data.Files.Add(new RecentAppFile { PackageName = ByteString.CopyFromUtf8(package) });
            data.Labels.Add(new RecentAppLabel { Content = ByteString.CopyFromUtf8(label), Format = format });
        }

        Add("not..valid", "不应错位");
        Add("org.demo", " 示例应用 ");
        Add("org.demo", "重复");
        Add("org.Demo", "另一个");
        Add("org." + new string('a', 125), "过长");
        Add("org.image", "图片", format: 1);
        Add("org.newline", "第一行\n第二行");
        Add("org.direction", "这是\u202e倒序");
        Add("org.long", new string('字', 129));
        Add("org.blank", " ");
        Add("org.invalid", "");
        data.Labels[^1].Content = ByteString.CopyFrom(0xc0, 0x80);

        var apps = await ReadAsync(new ProtoRecentApps { Action = 2, Data = data });
        CollectionAssert.AreEqual(new RecentPhoneApp[]
        {
            new("org.demo", "示例应用"), new("org.Demo", "另一个"), new("org.image", "org.image"),
            new("org.newline", "org.newline"), new("org.direction", "org.direction"),
            new("org.long", "org.long"), new("org.blank", "org.blank"),
            new("org.invalid", "org.invalid")
        }, apps.ToArray());
    }

    [TestMethod]
    public async Task PairsAvailableLabelsByOriginalIndex()
    {
        var data = new RecentAppsData();
        data.Files.Add(new RecentAppFile { PackageName = ByteString.CopyFromUtf8("org.first") });
        data.Files.Add(new RecentAppFile { PackageName = ByteString.CopyFromUtf8("org.second") });
        data.Labels.Add(new RecentAppLabel { Content = ByteString.CopyFromUtf8("只有一个名称") });
        var apps = await ReadAsync(new ProtoRecentApps { Action = 2, Data = data });
        CollectionAssert.AreEqual(new[] { "只有一个名称", "org.second" }, apps.Select(app => app.Name).ToArray());
    }

    [TestMethod]
    public async Task AcceptsDefaultActionWhenPhoneReturnsBody()
    {
        var data = new RecentAppsData();
        data.Files.Add(new RecentAppFile { PackageName = ByteString.CopyFromUtf8("org.default") });
        data.Labels.Add(new RecentAppLabel { Content = ByteString.CopyFromUtf8("默认动作") });
        var explicitZero = await ReadAsync(new ProtoRecentApps { Action = 0, Data = data });
        Assert.AreEqual(new RecentPhoneApp("org.default", "默认动作"), explicitZero.Single());

        var omitted = await ReadAsync(new ProtoRecentApps { Data = data });
        Assert.AreEqual(new RecentPhoneApp("org.default", "默认动作"), omitted.Single());

        var metadata = await ReadAsync(new ProtoRecentApps
        {
            AppInfo = { new RecentAppInfo { PackageName = ByteString.CopyFromUtf8("org.metadata") } }
        });
        Assert.AreEqual(new RecentPhoneApp("org.metadata", "org.metadata"), metadata.Single());
    }

    [TestMethod]
    public async Task ReadsMetadataOnlyOrEmptyResponseAndLimitsEveryRepeatedField()
    {
        var response = new ProtoRecentApps { Action = 2 };
        Assert.IsEmpty(await ReadAsync(response));
        for (int i = 0; i < NotificationApps.MaximumCount; i++)
            response.AppInfo.Add(new RecentAppInfo { PackageName = ByteString.CopyFromUtf8($"org.app{i}") });
        var apps = await ReadAsync(response);
        Assert.HasCount(NotificationApps.MaximumCount, apps);
        Assert.AreEqual(new RecentPhoneApp("org.app0", "org.app0"), apps[0]);
        response.Data = new RecentAppsData();
        Assert.HasCount(NotificationApps.MaximumCount, await ReadAsync(response));
        response.AppInfo.Add(new RecentAppInfo());
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(response));

        response.AppInfo.Clear();
        for (int i = 0; i <= NotificationApps.MaximumCount; i++) response.Data.Files.Add(new RecentAppFile());
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(response));
        response.Data.Files.Clear();
        for (int i = 0; i <= NotificationApps.MaximumCount; i++) response.Data.Labels.Add(new RecentAppLabel());
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(response));
    }

    [TestMethod]
    [DataRow("05020000001002")] // 桌面控制消息
    [DataRow("4800000000")]
    [DataRow("48FFFFFFFF")]
    [DataRow("4801002000")] // 2 MiB + 1
    [DataRow("4802000000100200")] // 超出声明长度
    [DataRow(Query)] // 只有请求回显，通道结束前没有应答
    [DataRow(Query + Query)] // 重复回显
    [DataRow(Query + "4801002000")] // 回显后的应答超限
    [DataRow("48040000000A001001" + EmptyResponse)] // 动作 1 携带 data
    [DataRow("480400000010012000" + EmptyResponse)] // 动作 1 携带额外字段
    [DataRow("4803000000108100" + EmptyResponse)] // 动作 1 使用非规范编码
    [DataRow(EmptyResponse + EmptyResponse)] // 合包中的多份应答
    [DataRow(Query + EmptyResponse + EmptyResponse)]
    [DataRow(EmptyResponse + Query)] // 应答后还有回显
    [DataRow("48020000001000")] // action=0 但没有响应载体
    [DataRow("480400000010011002")] // 重复动作
    [DataRow("48060000000A000A001002")] // 重复载体
    [DataRow("480400000023241002")] // 不接受组类型
    [DataRow("48040000000AFF1002")] // 截断的子消息
    [DataRow("48050000000A01121002")] // 跨界的 File
    [DataRow("4803000000100280")] // 截断的标签
    public async Task RejectsMalformedFramesAndClearsReceivedData(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        await using var channel = new ResponseChannel(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => XiaomiRecentAppsProtocol.ReadAsync(channel, default));
        Assert.IsTrue(bytes.All(value => value == 0));
    }

    private static async Task<IReadOnlyList<RecentPhoneApp>> ReadAsync(ProtoRecentApps response)
    {
        var frame = new byte[5 + response.CalculateSize()];
        frame[0] = 72;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), frame.Length - 5);
        response.WriteTo(frame.AsSpan(5));
        await using var channel = new ResponseChannel(frame);
        var apps = await XiaomiRecentAppsProtocol.ReadAsync(channel, default);
        Assert.IsTrue(frame.All(value => value == 0));
        return apps;
    }

    private sealed class ResponseChannel(params byte[][] packets) : IXiaomiMediaChannel
    {
        private int _next;

        public Task<byte[]> ReceiveAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(_next < packets.Length ? packets[_next++] : Array.Empty<byte>());
        }

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token, bool waitForAck = true) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
