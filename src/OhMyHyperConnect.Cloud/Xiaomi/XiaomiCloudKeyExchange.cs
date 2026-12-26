using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

/// <summary>一次信任设备验证或历史版本请求。临时 RSA 密钥只解封本次请求的响应。</summary>
internal sealed class XiaomiCloudKeyExchange : IDisposable
{
    private const int Hsid = 2;
    private const int ClientSecureLevel = 900000;
    private const int TagLength = XiaomiCloudGcm.TagSize;
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly string[] CodeFields =
        ["hsid", "userId", "clientSecureLevel", "tag", "tpubString", "captchaCode"];
    private static readonly string[] TokenFields =
        ["hsid", "userId", "clientSecureLevel", "nonce", "serverSignZone", "tpubString", "encryptToken"];

    private readonly RSA _client;
    private readonly string _publicKey;
    private readonly string _userId;
    private readonly string _scope;
    private readonly int _zone;
    private readonly JsonElement _nonce;
    private readonly JsonElement _signZone;

    internal XiaomiCloudKeyExchange(JsonElement challenge, string userId, string scope)
    {
        _userId = userId;
        _scope = scope;
        _zone = ServerZone(challenge);
        _nonce = ChallengeField(challenge, "nonce");
        _signZone = ChallengeField(challenge, "serverSignZone");
        _client = RSA.Create(2048);
        // 小米 Web 使用 PKCS#1 PEM，末行之后保留 LF。签名摘要和实际提交的内容必须逐字节一致。
        _publicKey = _client.ExportRSAPublicKeyPem().ReplaceLineEndings("\n") + "\n";
    }

    internal static int ServerZone(JsonElement challenge)
    {
        if (!challenge.TryGetProperty("e2eeStatus", out var status) || status.ValueKind != JsonValueKind.String)
            throw InvalidTicket();
        if (!status.ValueEquals("open"))
            throw new CloudVerificationException(status.ValueEquals("close")
                ? "当前账号的高级数据保护已关闭，请刷新列表。" : "无法确认高级数据保护状态，请稍后重试。", true);
        if (!int.TryParse(ChallengeField(challenge, "zone").ToString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var zone)) throw InvalidTicket();
        _ = XiaomiCloudServerKeys.ForZone(zone);
        return zone;
    }

    private static JsonElement ChallengeField(JsonElement challenge, string field)
    {
        if (!challenge.TryGetProperty(field, out var value) ||
            value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String) ||
            value.ToString() is not { Length: > 0 and <= 1024 } text || text.Contains('~') || text.Any(char.IsControl))
            throw InvalidTicket();
        return value;
    }

    internal string CreateRequest(ReadOnlySpan<char> secret, int? beforeVersion)
    {
        var useCode = !beforeVersion.HasValue;
        if (!ulong.TryParse(_userId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id.ToString(CultureInfo.InvariantCulture) != _userId || secret.IsEmpty || secret.Length > 8192)
            throw InvalidTicket();

        var prefix = useCode
            ? FormattableString.Invariant($"{Hsid}~{id}~{ClientSecureLevel}~1~{_publicKey}~")
            : FormattableString.Invariant($"{Hsid}~{id}~{ClientSecureLevel}~{_nonce}~{_signZone}~{_publicKey}~");
        var ticket = new ArrayBufferWriter<byte>(2048 + secret.Length * 6);
        string encrypted;
        try
        {
            using (var writer = new Utf8JsonWriter(ticket))
            {
                writer.WriteStartObject();
                writer.WriteNumber("hsid", Hsid);
                writer.WriteNumber("userId", id);
                writer.WriteNumber("clientSecureLevel", ClientSecureLevel);
                writer.WriteString("tag", "1");
                writer.WritePropertyName("nonce");
                _nonce.WriteTo(writer);
                writer.WritePropertyName("serverSignZone");
                _signZone.WriteTo(writer);
                writer.WriteString("tpubString", _publicKey);
                writer.WriteString(useCode ? "captchaCode" : "encryptToken", secret);
                writer.WriteString("clientSign", Digest(prefix, secret));
                writer.WriteStartArray("clientSignField");
                foreach (var field in useCode ? CodeFields : TokenFields) writer.WriteStringValue(field);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            encrypted = Seal(ticket.WrittenSpan);
        }
        finally
        {
            ticket.Clear();
        }

        var fields = new Dictionary<string, object>
        {
            ["hsid"] = Hsid,
            ["shaType"] = "SHA1",
            ["nameSpace"] = _scope,
            ["appId"] = "micloud",
            ["nonce"] = _nonce,
            ["tpubString"] = _publicKey,
            ["clientSecureLevel"] = ClientSecureLevel,
            [useCode ? "clientTicket" : "clientTokenTicket"] = encrypted
        };
        if (beforeVersion.HasValue) fields["lastAppKeyVersion"] = beforeVersion.Value;
        return JsonSerializer.Serialize(fields);
    }

    private static string Digest(string prefix, ReadOnlySpan<char> secret)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(Encoding.UTF8.GetBytes(prefix));
        var bytes = new byte[Encoding.UTF8.GetByteCount(secret)];
        try
        {
            Encoding.UTF8.GetBytes(secret, bytes);
            digest.AppendData(bytes);
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            digest.GetHashAndReset(hash);
            return Base64Url.EncodeToString(hash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private string Seal(ReadOnlySpan<byte> clear)
    {
        using var server = RSA.Create();
        server.ImportRSAPublicKey(Convert.FromBase64String(XiaomiCloudServerKeys.ForZone(_zone)), out _);
        var iv = RandomNumberGenerator.GetBytes(12);
        var aad = RandomNumberGenerator.GetBytes(16);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var aes = new AesGcm(key, TagLength);
            var encrypted = new byte[clear.Length + TagLength];
            aes.Encrypt(iv, clear, encrypted.AsSpan(0, clear.Length), encrypted.AsSpan(clear.Length), aad);
            // 接口 shaType 指的是服务端 RSA-OAEP 的哈希，票据内字段摘要使用 SHA-256。
            var wrapped = server.Encrypt(key, RSAEncryptionPadding.OaepSHA1);
            return string.Join('~', _zone.ToString(CultureInfo.InvariantCulture), Base64Url.EncodeToString(wrapped),
                Base64Url.EncodeToString(iv), Base64Url.EncodeToString(encrypted), Base64Url.EncodeToString(aad));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    internal char[]? ReadKeys(JsonElement data, Dictionary<int, byte[]> keys, int? beforeVersion)
    {
        var ciphertext = Decode(data, beforeVersion.HasValue ? "appkeyTicket" : "tokenAppkeyTicket", MaxResponseBytes);
        var wrapped = Decode(data, "tephemeralKey", 256);
        var iv = Decode(data, "ephemeralKeyIv", 16);
        var aad = Decode(data, "ephemeralKeyAad", 1024);
        if (ciphertext.Length <= TagLength || iv.Length is not (12 or 16) || wrapped.Length != 256)
            throw InvalidTicket();
        var clear = new byte[ciphertext.Length - TagLength];
        var key = _client.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA1);
        try
        {
            XiaomiCloudGcm.Decrypt(key, iv, ciphertext, clear, aad);
            using var payload = JsonDocument.Parse(clear, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8
            });
            var root = payload.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("userId", out var owner) && owner.ToString() != _userId ||
                root.TryGetProperty("nameSpace", out var scope) && scope.ToString() != _scope ||
                root.TryGetProperty("appId", out var appId) && appId.ToString() != "micloud" ||
                !root.TryGetProperty("appKey", out var list) || list.ValueKind != JsonValueKind.Array ||
                list.GetArrayLength() is 0 or > 128)
                throw InvalidTicket();
            foreach (var entry in list.EnumerateArray())
            {
                if (!TryVersion(entry, out var version) || version >= beforeVersion || keys.ContainsKey(version))
                    throw InvalidTicket();
                var appKey = Decode(entry, "appKey", 32);
                if (appKey.Length is not (16 or 24 or 32))
                {
                    CryptographicOperations.ZeroMemory(appKey);
                    throw InvalidTicket();
                }
                keys.Add(version, appKey);
            }
            if (beforeVersion.HasValue || !root.TryGetProperty("encryptToken", out var token)) return null;
            return ReadString(token, 8192);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal static bool TryVersion(JsonElement info, out int version)
    {
        version = -1;
        return info.ValueKind == JsonValueKind.Object && info.TryGetProperty("appKeyVersion", out var field) &&
            field.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
            int.TryParse(field.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out version);
    }

    private static char[] ReadString(JsonElement field, int limit)
    {
        if (field.ValueKind != JsonValueKind.String) throw InvalidTicket();
        var raw = JsonMarshal.GetRawUtf8Value(field);
        if (raw.Length > 6 * limit + 2) throw InvalidTicket();
        var reader = new Utf8JsonReader(raw);
        if (!reader.Read() || reader.TokenType != JsonTokenType.String) throw InvalidTicket();
        var text = new char[Math.Min(reader.ValueSpan.Length, limit)];
        try
        {
            var size = reader.CopyString(text);
            if (size == 0) throw InvalidTicket();
            return text[..size];
        }
        finally { Array.Clear(text); }
    }

    private static byte[] Decode(JsonElement owner, string name, int limit)
    {
        if (!owner.TryGetProperty(name, out var field)) throw InvalidTicket();
        var text = ReadString(field, (limit + 2) / 3 * 4);
        try
        {
            byte[] bytes;
            if (Base64Url.IsValid(text)) bytes = Base64Url.DecodeFromChars(text);
            else if (Base64.IsValid(text)) bytes = Convert.FromBase64CharArray(text, 0, text.Length);
            else throw InvalidTicket();
            if (bytes.Length <= limit) return bytes;
            CryptographicOperations.ZeroMemory(bytes);
            throw InvalidTicket();
        }
        finally { Array.Clear(text); }
    }

    internal static CloudVerificationException InvalidTicket() =>
        new("无法校验小米云服务返回的设备授权，请重新获取验证码。", true);

    public void Dispose() => _client.Dispose();
}
