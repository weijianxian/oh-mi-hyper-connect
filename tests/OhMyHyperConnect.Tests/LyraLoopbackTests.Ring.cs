using System.Net;
using System.Text;
using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

public sealed partial class LyraLoopbackTests
{
    private const string SharedChannelName = "com.milink.service:shared_channel";

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PhoneRingStartsAndStopsOnOneEncryptedSharedChannel(bool plaintextPort)
    {
        var token = _deadline.Token;
        using var issuer = new AccountTests.OfflineXiaomi();
        var account = new XiaomiAccountService(_directory.FullName, issuer.CreateHandler);
        await account.SignInAsync(_ => Task.CompletedTask, token);
        await account.SaveDeviceNameAsync("回环电脑", token);
        using var pc = await account.OpenAsync(false, token);
        using var phone = CreateCameraPhone(issuer.Authority, pc.Uid);
        using var endpoint = Bind();
        var device = new TransferDevice($"{endpoint.LocalEndPoint}/{phone.FullId}", "模拟手机") { StableId = phone.FullId };
        await using var session = new DeviceSession(device, new XiaomiTransferTransport(account), new FakeClipboard());
        var phases = Channel.CreateBounded<DeviceRingProgress>(3);
        var progress = new Progress<DeviceRingProgress>(phase => phases.Writer.TryWrite(phase));
        var start = session.SetRingAsync(true, progress, token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token, peerService: SharedChannel());
        await using var media = await AcceptCameraMediaAsync(link, pc, phone, SharedChannelName, 129, 2,
            plaintextPort, token);

        AssertRingRequest(await media.ReceiveAsync(token), 1, $"{pc.Uid}/回环电脑/");
        Assert.AreEqual(DeviceRingProgress.WaitingForPhone, await phases.Reader.ReadAsync(token));
        await media.SendAsync(Convert.FromHexString("06010100"), token);
        Assert.AreEqual(DeviceRingProgress.Accepted, await phases.Reader.ReadAsync(token));
        await media.SendAsync(Convert.FromHexString("06010464"), token);
        Assert.AreEqual(DeviceRingProgress.Ringing, await phases.Reader.ReadAsync(token));

        // 模拟用户在响铃中点击停止，原通道继续接收停止请求和回执。
        var stop = session.SetRingAsync(false, progress, token);
        Assert.AreSame(start, stop);
        AssertRingRequest(await media.ReceiveAsync(token), 2, "userName/deviceName/");
        await media.SendAsync(Convert.FromHexString("06010265"), token, waitForAck: false);
        Assert.AreEqual(DeviceRingResult.Stopped, await stop.WaitAsync(token));
    }

    private static void AssertRingRequest(byte[] frame, byte method, string prefix)
    {
        CollectionAssert.AreEqual(new byte[] { 3, 0, method }, frame[..3]);
        var body = Encoding.UTF8.GetString(frame.AsSpan(3));
        StringAssert.StartsWith(body, prefix);
        var timestamp = body[prefix.Length..];
        Assert.AreEqual(13, timestamp.Length);
        Assert.IsTrue(timestamp.All(char.IsAsciiDigit));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PhonePowerUsesEncryptedSharedChannel(bool plaintextPort)
    {
        var token = _deadline.Token;
        using var issuer = new TestXiaomiAuthority();
        using var pc = issuer.CreateAccount(_directory.FullName, receive: false);
        using var phone = CreateCameraPhone(issuer, pc.Uid);
        using var endpoint = Bind();
        var connecting = XiaomiLyraClient.ConnectAsync(pc, (IPEndPoint)endpoint.LocalEndPoint!, "回环电脑", token);
        await using var link = await XiaomiKcpServerLink.StartAsync(endpoint, IPAddress.Loopback, token);
        await NegotiateAsync(link, pc, phone, false, token, peerService: SharedChannel());
        await using var client = await connecting;
        var device = new TransferDevice($"{endpoint.LocalEndPoint}/{phone.FullId}", "模拟手机") { StableId = phone.FullId };
        var query = client.GetDevicePowerAsync(device, token);
        await using var media = await AcceptCameraMediaAsync(link, pc, phone, SharedChannelName, 129, 2,
            plaintextPort, token);
        Assert.AreEqual("020080", Convert.ToHexString(await media.ReceiveAsync(token)));
        await media.SendAsync(Convert.FromHexString("0501804C01"), token, waitForAck: false);
        Assert.AreEqual(new DevicePower(76, true), await query.WaitAsync(token));
    }
}
