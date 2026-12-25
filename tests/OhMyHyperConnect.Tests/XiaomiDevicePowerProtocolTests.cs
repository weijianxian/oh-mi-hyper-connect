using Google.Protobuf;
using Hyperclix.Proto.Lyra;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiDevicePowerProtocolTests
{
    [TestMethod]
    public void RequiresAnActiveSharedChannelFromTheAuthenticatedPeer()
    {
        var identity = "1234ABCD".PadRight(64, '0');
        var device = new NetworkDevice { ShortId = "1234abcd", FullId = ByteString.CopyFromUtf8(identity) };
        bool Available() => XiaomiDevicePowerProtocol.IsAdvertised(device, identity);
        Assert.IsFalse(Available());
        var service = new DeviceService { App = "com.milink.service", Name = "shared_channel" };
        device.Services.Add(service);
        Assert.IsTrue(Available());
        service.Status = 0;
        Assert.IsFalse(Available());
        service.Status = 1;
        service.Data = ByteString.CopyFrom([0]);
        Assert.IsFalse(Available());
        service.Data = ByteString.CopyFrom([1]);
        Assert.IsTrue(Available());
        service.App = "pcmanager";
        Assert.IsFalse(Available());
        service.App = "com.milink.service";
        service.Name = "universalClipboard";
        Assert.IsFalse(Available());
        service.Name = "shared_channel";
        device.ShortId = "87654321";
        Assert.IsFalse(Available());
        device.ShortId = "1234ABCD";
        device.FullId = ByteString.CopyFromUtf8("1234ABCD".PadRight(64, '1'));
        Assert.IsFalse(Available());
    }

    [TestMethod]
    public void ReadsDeviceProfileResponsesWithAValidPrefixAndRange()
    {
        CollectionAssert.AreEqual(new byte[] { 2, 0, 128 }, XiaomiDevicePowerProtocol.Request());
        Assert.AreEqual(new DevicePower(0, false), XiaomiDevicePowerProtocol.ReadResponse([5, 1, 128, 0, 0]));
        Assert.AreEqual(new DevicePower(100, true), XiaomiDevicePowerProtocol.ReadResponse([5, 1, 128, 100, 2]));
        Assert.AreEqual(new DevicePower(76, true),
            XiaomiDevicePowerProtocol.ReadResponse([5, 1, 128, 76, 1, 0, 0, 0, 0, 0, 0]));
        Assert.AreEqual(new DevicePower(58, true),
            XiaomiDevicePowerProtocol.ReadResponse([5, 1, 128, 58, 1, 8, 9, 10]));

        foreach (byte[] invalid in new byte[][]
        {
            [], [2, 0, 128], [1, 128, 76, 1], [5, 1, 128, 76], [2, 1, 128, 76, 1],
            [6, 1, 128, 76, 1], [5, 0, 128, 76, 1], [5, 1, 129, 76, 1], [5, 1, 128, 101, 1],
        })
            Assert.IsNull(XiaomiDevicePowerProtocol.ReadResponse(invalid), Convert.ToHexString(invalid));
    }
}
