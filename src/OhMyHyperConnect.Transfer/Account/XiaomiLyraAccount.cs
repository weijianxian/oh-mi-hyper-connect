// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client/XiaomiLyraIdentity.cs).
// 将设备身份验证与存储分离，每个连接独占并释放自己的密钥和证书。
using System.Buffers.Text;
using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed record XiaomiDeviceIdentity(string DeviceId, byte[] PrivateKey, string Certificate) : IDisposable
{
    public void Dispose() => CryptographicOperations.ZeroMemory(PrivateKey);
}

internal sealed class XiaomiLyraAccount : IDisposable
{
    private XiaomiLyraAccount(
        string directory, string uid, string deviceId, int deviceType,
        ECDsa key, X509Certificate2 cert2, X509Certificate2 cert3)
    {
        Uid = uid;
        DeviceType = deviceType;
        Key = key;
        Cert2 = cert2;
        Cert3 = cert3;
        FullId = Convert.ToHexString(Hash(deviceId));
        AccountId = Convert.ToHexString(Hash(uid));
        Directory = Path.Combine(directory, FullId);
    }

    internal ECDsa Key { get; }
    internal X509Certificate2 Cert2 { get; }
    internal X509Certificate2 Cert3 { get; }
    internal int DeviceType { get; }
    internal string Uid { get; }
    internal string Directory { get; }
    internal string ShortId => FullId[..8];
    internal string FullId { get; }
    internal string AccountId { get; }

    internal static XiaomiLyraAccount Open(
        string directory, string uid, string issuer, XiaomiDeviceIdentity device, bool receive)
    {
        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(device.DeviceId))
            throw new InvalidDataException("小米账号或设备标识缺失。");

        var deviceType = DeviceTypeFor(receive);
        var key = ECDsa.Create();
        X509Certificate2? cert2 = null;
        X509Certificate2? cert3 = null;
        try
        {
            key.ImportPkcs8PrivateKey(device.PrivateKey, out var consumed);
            cert2 = X509Certificate2.CreateFromPem(issuer);
            cert3 = X509Certificate2.CreateFromPem(device.Certificate);
            VerifyIssuedCertificate(cert3, cert2);
            if (CommonName(cert3) != DeviceSubject(uid, DeviceHash(device.DeviceId), deviceType))
                throw new InvalidDataException("本机设备证书与小米账号或设备身份不匹配。");

            if (consumed != device.PrivateKey.Length ||
                !key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(cert3.PublicKey.ExportSubjectPublicKeyInfo()))
                throw new InvalidDataException("本机设备私钥与证书不匹配。");

            return new XiaomiLyraAccount(directory, uid, device.DeviceId, deviceType, key, cert2, cert3);
        }
        catch
        {
            cert3?.Dispose();
            cert2?.Dispose();
            key.Dispose();
            throw;
        }
    }

    internal static int DeviceTypeFor(bool receive) =>
        (int)(receive ? XiaomiLyraProtocol.OtherPcDeviceType : XiaomiLyraProtocol.PcDeviceType);

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    internal static string DeviceHash(string deviceId) => Base64Url.EncodeToString(Hash(deviceId));

    internal static string DeviceSubject(string uid, string deviceHash, int deviceType) =>
        $"lyra.{DeviceHash(deviceHash + uid)}.{deviceHash}.{deviceType}";

    internal X509Certificate2 ValidatePeerCertificate(
        X509Certificate2 peer, int expectedType, string? expectedShort = null)
    {
        VerifyIssuedCertificate(peer, Cert2);
        var parts = PeerIdentity(peer);
        if (!int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var type) ||
            type != expectedType)
            throw new InvalidDataException("对端证书与发现的设备类型不匹配。");
        if (parts[1] != DeviceHash(parts[2] + Uid))
            throw new InvalidDataException("对端设备登录了其他小米账号。");
        if (parts.Length == 5 &&
            (!int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var branch) ||
             (branch & 1) != 0))
            throw new InvalidDataException("不支持该小米物联网设备证书。");

        var shortId = DecodeShortId(parts[2]);
        if (expectedShort is not null && !shortId.Equals(expectedShort, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("对端证书与发现的设备标识不匹配。");
        return peer;
    }

    internal static string ShortIdForCertificate(X509Certificate2 certificate) =>
        DecodeShortId(PeerIdentity(certificate)[2]);

    internal static string FullIdForCertificate(X509Certificate2 certificate) =>
        Convert.ToHexString(Base64Url.DecodeFromChars(PeerIdentity(certificate)[2]));

    private static string DecodeShortId(string encoded)
    {
        var bytes = Base64Url.DecodeFromChars(encoded);
        if (bytes.Length < 4)
            throw new InvalidDataException("对端设备标识过短。");
        return Convert.ToHexString(bytes.AsSpan(0, 4));
    }

    private static string[] PeerIdentity(X509Certificate2 certificate)
    {
        var parts = CommonName(certificate).Split('.');
        if (parts.Length is not (4 or 5) || parts[0] != "lyra")
            throw new InvalidDataException("对端证书中的设备身份无效。");
        return parts;
    }

    private static string CommonName(X509Certificate2 certificate)
    {
        foreach (var name in certificate.SubjectName.EnumerateRelativeDistinguishedNames())
        {
            if (!name.HasMultipleElements && name.GetSingleElementType().Value == "2.5.4.3" &&
                name.GetSingleElementValue() is { Length: > 0 } commonName)
                return commonName;
        }
        throw new InvalidDataException("小米设备证书缺少通用名称。");
    }

    // 以登录时从小米取得的二级证书为信任锚，离线校验 Lyra 设备证书。
    private static void VerifyIssuedCertificate(X509Certificate2 certificate, X509Certificate2 issuer)
    {
        var now = DateTime.UtcNow;
        if (now < issuer.NotBefore.ToUniversalTime() || now > issuer.NotAfter.ToUniversalTime() ||
            now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            throw new InvalidDataException("小米证书已过期或尚未生效。");

        var reader = new AsnReader(certificate.RawDataMemory, AsnEncodingRules.DER);
        var sequence = reader.ReadSequence();
        var signedData = sequence.ReadEncodedValue();
        var algorithm = sequence.ReadSequence().ReadObjectIdentifier();
        var signature = sequence.ReadBitString(out var unusedBits);
        sequence.ThrowIfNotEmpty();
        reader.ThrowIfNotEmpty();

        if (unusedBits == 0 && algorithm == "1.2.840.10045.4.3.2")
        {
            using var key = issuer.GetECDsaPublicKey();
            if (key is not null && key.VerifyData(signedData.Span, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence))
                return;
        }
        else if (unusedBits == 0 && algorithm == "1.2.840.113549.1.1.11")
        {
            using var key = issuer.GetRSAPublicKey();
            if (key is not null && key.VerifyData(signedData.Span, signature, HashAlgorithmName.SHA256,
                    RSASignaturePadding.Pkcs1))
                return;
        }
        throw new InvalidDataException("小米设备证书签名无效。");
    }

    public void Dispose()
    {
        Cert3.Dispose();
        Cert2.Dispose();
        Key.Dispose();
    }
}
