using System.Net;
using System.Text;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiLyraDiscoveryTests
{
    private static readonly DeviceReconnectHint Hint = new("192.168.1.20", 34567, "adapter-1",
        "192.168.1.10", 24, "192.168.1.1", DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));

    private const string Phone = "AkEBAQIDBAUGAAUZLxcBAwoDAYhGAgVQaG9uZQ==";

    [TestMethod]
    public void SplitAppDataAcceptsPaddedAndUnpaddedBase64()
    {
        var legacy = Convert.ToBase64String([0, 0, 3, 0, 0, 0, 0, 2, 9, .. "Xiaomi 14"u8, 10, 3, 1, 0x88, 0x46]);
        foreach (var (value, expected) in new[]
        {
            (Phone, new XiaomiLyraAppData("Phone", 34886, 1)),
            (legacy, new XiaomiLyraAppData("Xiaomi 14", 34886, 3))
        })
        {
            Assert.AreEqual(expected, Parse(value));
            var joined = XiaomiLyraDiscovery.JoinedAppData(
                ["AppData=" + value[..13], "MediumType=256", "appdata=" + value[13..].TrimEnd('='), "DebugInfo=0"]);
            Assert.AreEqual(expected, Parse(joined));
        }
    }

    [TestMethod]
    public void ExtensionLengthAndLegacyFlagsDetermineTheFirstField()
    {
        byte[] fields = [10, 3, 1, 0x88, 0x46, 2, 5, .. "Phone"u8];
        var expected = new XiaomiLyraAppData("Phone", 34886, 1);
        foreach (byte[] header in new byte[][]
        {
            [3, 0x41, 1, 1, 2, 3, 4, 5, 6, 5, 0x19, 0x2f, 0x17, 1, 3],
            [3, 0x41, 1, 1, 2, 3, 4, 5, 6, 0],
            [2, 0x41, 1, 1, 2, 3, 4, 5, 6, 1, 0, .. new byte[256]],
            [2, 0x41, 1, 1, 2, 3, 4, 5, 6],
            [0, 7, 1, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11],
        })
            Assert.AreEqual(expected, Parse(Convert.ToBase64String([.. header, .. fields])));

        byte[] nameFirst = [2, 0x41, 1, 1, 2, 3, 4, 5, 6, 2, 5, .. "Phone"u8, 10, 3, 1, 0x88, 0x46];
        Assert.AreEqual(expected, Parse(Convert.ToBase64String(nameFirst)));
    }

    [TestMethod]
    public void LongLegacyV2FieldsFallBackOnlyWhenTheExtensionHasNoUsableEndpoint()
    {
        byte[] nameFirst = [2, 0x41, 1, 1, 2, 3, 4, 5, 6, 2, 5, .. "Phone"u8, 10, 3, 1, 0x88, 0x46];
        byte[] legacy = [.. nameFirst, 0x7e, 0xff, .. new byte[255], 0x7f, 0xf8, .. new byte[248]];
        Assert.AreEqual(528, legacy.Length);
        var expected = new XiaomiLyraAppData("Phone", 34886, 1);
        Assert.AreEqual(expected, Parse(Convert.ToBase64String(legacy)));
        Assert.AreEqual(expected, Parse(Convert.ToBase64String([.. legacy, 0x70, 1, 0])));
        Assert.IsNull(Parse(Convert.ToBase64String(legacy[..^1])));
        Assert.IsNull(Parse(Convert.ToBase64String([.. legacy, 0x70])));

        byte[] portFirst = [2, 0x41, 1, 1, 2, 3, 4, 5, 6, 10, 3, 1, 0x88, 0x46, .. new byte[2560]];
        Assert.AreEqual(new XiaomiLyraAppData("", 34886, 1), Parse(Convert.ToBase64String(portFirst)));

        // 两种解释都有端口时，扩展内的旧名称和旧端口都不能进入结果。
        byte[] extended = [.. legacy, 10, 3, 1, 0x12, 0x34];
        Assert.AreEqual(new XiaomiLyraAppData("", 0x1234, 1), Parse(Convert.ToBase64String(extended)));
    }

    [TestMethod]
    public void ExtensionBytesCannotSupplyAPortWithoutAValidLegacyV2Start()
    {
        byte[] header = [2, 0x41, 1, 1, 2, 3, 4, 5, 6];
        byte[] endpoint = [10, 3, 1, 0x88, 0x46];
        foreach (byte[] invalid in new byte[][]
        {
            [.. header, 1, 0, .. endpoint, 0x7e, 249, .. new byte[249]],
            [.. header, 2, 5, .. new byte[5], .. endpoint, 0x7e, 255, .. new byte[255], 0x7f, 248, .. new byte[248]],
            [.. header, 2, 1, 0xff, .. endpoint],
            [.. header, 2, 1, 0x20, .. endpoint],
            [.. header, 10, 3, 0, 0x12, 0x34, .. endpoint],
            [.. header, 10, 3, 1, 0, 0, .. endpoint],
            [3, 0x41, 1, 1, 2, 3, 4, 5, 6, 2, 5, .. "Phone"u8, .. endpoint],
        })
            Assert.IsNull(Parse(Convert.ToBase64String(invalid)));
    }

    [TestMethod]
    public void RejectsBadPaddingTruncatedFieldsAndInvalidEndpoints()
    {
        Assert.IsNull(Parse(Phone[..^1]));
        Assert.IsNull(Parse(Phone[..^3]));
        Assert.IsNull(Parse(Phone.Insert(8, "=")));
        byte[] header = [3, 0x41, 1, 1, 2, 3, 4, 5, 6];
        byte[] endpoint = [10, 3, 1, 0x88, 0x46];
        foreach (byte[] invalid in new byte[][]
        {
            [.. header],
            [.. header, 6, .. endpoint],
            [.. header, 5, .. endpoint],
            [.. header, 0, .. endpoint, 2],
            [.. header, 0, .. endpoint, 2, 2, 1],
            [.. header, 0, 10, 3, 1, 0, 0],
            [.. header, 0, 10, 3, 0, 0x88, 0x46],
            [2, 0x41, 1, 1, 2, 3, 4, 5, 6, 0, 9, .. endpoint],
            [2, 0x41, 1, 1, 2, 3, 4, 5, 6, 1, 0, .. endpoint],
            [2, 0x41, 1, 1, 2, 3, 4, 5, 6, 2, 0, .. endpoint],
            [2, 0x41, 1, 1, 2, 3, 4, 5, 6, 10, 0, .. endpoint],
        })
            Assert.IsNull(Parse(Convert.ToBase64String(invalid)), Convert.ToHexString(invalid));
    }

    [TestMethod]
    public void ReconnectHintExpiresAtExactlyOneDayAndRejectsFutureVerification()
    {
        var expires = Hint.VerifiedAt.AddHours(24);
        Assert.IsFalse(XiaomiLyraDiscovery.TryGetEndpoint(Hint, Hint.VerifiedAt.AddTicks(-1), out _));
        Assert.IsTrue(XiaomiLyraDiscovery.TryGetEndpoint(Hint, Hint.VerifiedAt, out _));
        Assert.IsTrue(XiaomiLyraDiscovery.TryGetEndpoint(Hint, expires.AddTicks(-1), out _));
        Assert.IsFalse(XiaomiLyraDiscovery.TryGetEndpoint(Hint, expires, out _));
        Assert.IsFalse(XiaomiLyraDiscovery.TryGetEndpoint(Hint, expires.AddDays(1), out _));
    }

    [TestMethod]
    [DataRow("10.0.0.1", 1)]
    [DataRow("172.16.0.2", 65535)]
    [DataRow("172.31.255.254", 34886)]
    [DataRow("192.168.1.20", 34567)]
    public void ReconnectEndpointPreservesPrivateIpv4AndAuthenticationPort(string address, int port)
    {
        var hint = Hint with { Address = address, Port = port };
        Assert.IsTrue(XiaomiLyraDiscovery.TryGetEndpoint(hint, hint.VerifiedAt, out var peer));
        Assert.AreEqual(new IPEndPoint(IPAddress.Parse(address), port), peer);
    }

    [TestMethod]
    public void ReconnectEndpointRejectsMalformedOrNonPrivateAddressesAndInvalidBounds()
    {
        foreach (var address in new[]
        {
            "", "phone.local", "10.1", "192.168.1.020", "192.168.1.256", "::ffff:192.168.1.20",
            "0.0.0.0", "127.0.0.1", "169.254.1.1", "172.15.255.254", "172.32.0.1", "192.0.2.1", "224.0.0.251"
        })
            Assert.IsFalse(XiaomiLyraDiscovery.TryGetEndpoint(Hint with { Address = address },
                Hint.VerifiedAt, out _), address);

        foreach (var hint in new[]
        {
            Hint with { Port = -1 }, Hint with { Port = 0 }, Hint with { Port = 65536 },
            Hint with { AdapterId = " " }, Hint with { PrefixLength = 0 }, Hint with { PrefixLength = 32 }
        })
            Assert.IsFalse(XiaomiLyraDiscovery.TryGetEndpoint(hint, Hint.VerifiedAt, out _), hint.ToString());
    }

    [TestMethod]
    public void ReconnectRequiresTheSameAdapterLocalAddressPrefixAndGateway()
    {
        var known = Remembered('A', Hint);
        foreach (var route in new DeviceReconnectHint?[]
        {
            null, Hint with { AdapterId = "adapter-2" }, Hint with { LocalAddress = "192.168.1.11" },
            Hint with { PrefixLength = 25 }, Hint with { Gateway = "192.168.1.254" }, Hint with { Gateway = "" }
        })
        {
            var candidates = XiaomiLyraDiscovery.ReconnectCandidates([], [known], Hint.VerifiedAt,
                (_, _) => route);
            Assert.IsEmpty(candidates.ToArray(), route?.ToString() ?? "无可用路由");
        }
    }

    [TestMethod]
    public void ReconnectPrefersLivePortsAndKeepsValidHintsForOtherAddresses()
    {
        var live = new XiaomiLyraEndpoint(Hint.Address, Hint.Port + 1, "手机", 1, "phone._lyra-mdns._udp.local.");
        var expired = Hint with { Address = "192.168.1.21", VerifiedAt = Hint.VerifiedAt.AddHours(-24) };
        var other = Hint with { Address = "192.168.1.22" };
        var candidates = XiaomiLyraDiscovery.ReconnectCandidates([live],
            [Remembered('A', Hint), Remembered('B', expired), Remembered('C', null), Remembered('D', other)],
            Hint.VerifiedAt, (peer, _) =>
            {
                Assert.AreEqual(other.Address, peer.Address.ToString(), "只查询未被实时发现且提示有效的地址。");
                return other;
            });
        Assert.AreEqual(other, candidates.Single().ReconnectHint);
    }

    [TestMethod]
    public void ReconnectUsesTheNewestValidIdentityAndPortPerAddress()
    {
        var latest = Hint with { Port = 45678, VerifiedAt = Hint.VerifiedAt.AddMinutes(1) };
        var moved = latest with { AdapterId = "adapter-2", VerifiedAt = latest.VerifiedAt.AddMinutes(1) };
        var other = Hint with { Address = "192.168.1.21", Port = latest.Port };
        var phone = Remembered('B', latest);
        var candidates = XiaomiLyraDiscovery.ReconnectCandidates([],
            [Remembered('A', Hint), phone, Remembered('C', moved), Remembered('D', other)],
            Hint.VerifiedAt.AddMinutes(3), (peer, verifiedAt) => Hint with
            {
                Address = peer.Address.ToString(), Port = peer.Port, VerifiedAt = verifiedAt
            }).ToArray();

        Assert.HasCount(2, candidates);
        Assert.AreEqual("192.168.1.20:45678", candidates[0].Id);
        Assert.AreEqual(phone.StableId, candidates[0].StableId);
        Assert.AreEqual(phone.Name, candidates[0].Name);
        Assert.AreEqual(latest, candidates[0].ReconnectHint);
        Assert.AreEqual("192.168.1.21:45678", candidates[1].Id);
        Assert.AreEqual(other, candidates[1].ReconnectHint);
    }

    private static RememberedDevice Remembered(char id, DeviceReconnectHint? hint) =>
        new(new string(id, 64), $"手机 {id}") { ReconnectHint = hint };

    private static XiaomiLyraAppData? Parse(string value) =>
        XiaomiLyraDiscovery.ParseAppData(Encoding.ASCII.GetBytes(value));
}
