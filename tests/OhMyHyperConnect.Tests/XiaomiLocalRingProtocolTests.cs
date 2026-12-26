using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiLocalRingProtocolTests
{
    private const string Uid = "12345678";

    [TestMethod]
    public void ReadAsyncRingStatesAndRejectUnrelatedReplies()
    {
        foreach (bool start in new[] { true, false })
        {
            Assert.AreEqual(300, XiaomiRingProtocol.ReadResponse(
                XiaomiLocalRingProtocol.Encode(null, LocalRingState.Interrupted), start));
            Assert.AreEqual(301, XiaomiRingProtocol.ReadResponse([6, 1, 4, 1, 0x2d], start));
            Assert.AreEqual(302, XiaomiRingProtocol.ReadResponse(
                XiaomiLocalRingProtocol.Encode(null, LocalRingState.TimedOut), start));
            Assert.IsNull(XiaomiRingProtocol.ReadResponse([3, 1, 4, 1, 0x2c], start));
            Assert.IsNull(XiaomiRingProtocol.ReadResponse([6, 0, 4, 1, 0x2e], start));
            Assert.IsNull(XiaomiRingProtocol.ReadResponse([6, 1, 4, 0, 100], start));
            Assert.IsNull(XiaomiRingProtocol.ReadResponse([6, 1, 4, 1, 0x31], start));
            byte other = start ? (byte)2 : (byte)1;
            Assert.IsNull(XiaomiRingProtocol.ReadResponse([6, 1, other, 1, 0x2c], start));
        }
    }

    [TestMethod]
    public void StartRequiresTheCurrentAccountDeviceNameAndTimestamp()
    {
        var valid = Request(1, "12345678/My PC/1700000000000");
        var request = XiaomiLocalRingProtocol.Decode(valid, Uid);
        Assert.AreEqual(new LocalRingRequest(LocalRingCommand.Start, 1700000000000), request);

        foreach (var invalid in new[]
        {
            Request(1, "87654321/My PC/1700000000000"),
            Request(1, "12345678//1700000000000"),
            Request(1, "12345678/My PC/"),
            Request(1, "12345678/My PC/not-a-time"),
            Request(1, "12345678/My PC/1700000000000/extra"),
            [.. Request(1, "12345678/My PC/1700000000000"), 0],
        })
            Assert.IsNull(XiaomiLocalRingProtocol.Decode(invalid, Uid), Convert.ToHexString(invalid));
    }

    [TestMethod]
    public void StopAcceptsReferencePayloadsWithOptionalTimestamp()
    {
        var cases = new (byte[] Frame, long Timestamp)[]
        {
            ([3, 0, 2], 0),
            (Request(2, "userName/deviceName/1700000000000"), 1700000000000),
            (Request(2, "userName/deviceName"), 0),
            (Request(2, "userName/deviceName/not-a-time"), 0),
            (Request(2, "userName/deviceName/1700000000000/extra"), 1700000000000),
            (Request(2, "12345678/My PC/1700000000000"), 1700000000000),
            (Request(2, "1700000000000"), 1700000000000),
            (Request(2, ""), 0),
        };
        foreach (var (frame, timestamp) in cases)
            Assert.AreEqual(new LocalRingRequest(LocalRingCommand.Stop, timestamp),
                XiaomiLocalRingProtocol.Decode(frame, Uid), Convert.ToHexString(frame));
    }

    [TestMethod]
    public void StopStillRequiresTheCurrentAccountWhenNamesArePresent()
    {
        Assert.IsNull(XiaomiLocalRingProtocol.Decode(Request(2, "87654321/My PC/1700000000000"), Uid));
        Assert.IsNull(XiaomiLocalRingProtocol.Decode([.. Request(2, "userName/deviceName/1700000000000"), 0], Uid));
        Assert.IsNull(XiaomiLocalRingProtocol.Decode([3, 0, 2, 0xff, 0xfe], Uid));
        Assert.IsNull(XiaomiLocalRingProtocol.Decode([6, 0, 2], Uid));
        Assert.IsNull(XiaomiLocalRingProtocol.Decode([3, 1, 2], Uid));
        Assert.IsNull(XiaomiLocalRingProtocol.Decode([3, 0, 9], Uid));
    }

    private static byte[] Request(byte method, string text) =>
        [3, 0, method, .. System.Text.Encoding.UTF8.GetBytes(text)];
}
