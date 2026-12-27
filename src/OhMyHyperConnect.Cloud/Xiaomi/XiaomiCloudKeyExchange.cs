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
    private readonly VerificationTrace _trace;

    internal XiaomiCloudKeyExchange(JsonElement challenge, string userId, string scope, VerificationTrace trace)
    {
        _trace = trace;
        _userId = userId;
        _scope = scope;
        _trace.Stage = VerificationStage.ChallengeStatus;
        _zone = ServerZone(challenge);
        _trace.Stage = VerificationStage.Nonce;
        _nonce = ChallengeField(challenge, "nonce");
        _trace.Stage = VerificationStage.SigningZone;
        _signZone = ChallengeField(challenge, "serverSignZone");
        _trace.Stage = VerificationStage.CreateRequest;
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
            value.ToString() is not { Length: > 0 and <= 1024 } text || text.Any(char.IsControl))
            throw InvalidTicket();
        // getEncInfo 的 nonce 可由多段组成。Web 端将它整体回传，历史请求的摘要也使用原值。
        if (field != "nonce" && text.Contains('~')) throw InvalidTicket();
        return value;
    }

    internal string CreateRequest(ReadOnlySpan<char> secret, long? beforeVersion)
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

    internal char[]? ReadKeys(JsonElement data, Dictionary<long, byte[]> keys, long? beforeVersion, long? total)
    {
        _trace.Stage = VerificationStage.Ticket;
        var ciphertext = Decode(data, beforeVersion.HasValue ? "appkeyTicket" : "tokenAppkeyTicket", MaxResponseBytes);
        if (ciphertext.Length <= TagLength) throw InvalidTicket();
        _trace.Stage = VerificationStage.WrappedKey;
        var wrapped = Decode(data, "tephemeralKey", 256);
        if (wrapped.Length != 256) throw InvalidTicket();
        _trace.Stage = VerificationStage.IV;
        var iv = Decode(data, "ephemeralKeyIv", 16);
        if (iv.Length is not (12 or 16)) throw InvalidTicket();
        _trace.Stage = VerificationStage.AdditionalData;
        var aad = Decode(data, "ephemeralKeyAad", 1024);
        _trace.Stage = VerificationStage.UnwrapKey;
        var clear = new byte[ciphertext.Length - TagLength];
        var key = _client.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA1);
        try
        {
            if (key.Length is not (16 or 24 or 32)) throw InvalidTicket();
            _trace.Stage = VerificationStage.Authenticate;
            XiaomiCloudGcm.Decrypt(key, iv, ciphertext, clear, aad);
            _trace.Stage = VerificationStage.Payload;
            using var payload = JsonDocument.Parse(clear, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8
            });
            var root = payload.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidTicket();
            _trace.Stage = VerificationStage.GrantAccount;
            if (root.TryGetProperty("userId", out var owner) && owner.ToString() != _userId) throw InvalidTicket();
            _trace.Stage = VerificationStage.GrantScope;
            if (root.TryGetProperty("nameSpace", out var scope) && scope.ToString() != _scope ||
                root.TryGetProperty("appId", out var appId) && appId.ToString() != "micloud") throw InvalidTicket();
            _trace.Stage = VerificationStage.KeyList;
            if (!root.TryGetProperty("appKey", out var list) || list.ValueKind != JsonValueKind.Array ||
                list.GetArrayLength() is 0 or > 128)
                throw InvalidTicket();
            foreach (var entry in list.EnumerateArray())
            {
                _trace.Stage = VerificationStage.Version;
                if (!TryVersion(entry, out var version) || version >= beforeVersion || keys.ContainsKey(version))
                    throw InvalidTicket();
                _trace.Stage = VerificationStage.AppKey;
                var appKey = Decode(entry, "appKey", 32);
                if (appKey.Length is not (16 or 24 or 32))
                {
                    CryptographicOperations.ZeroMemory(appKey);
                    throw InvalidTicket();
                }
                keys.Add(version, appKey);
            }
            // 仅缺少历史版本时才取续页标识。单页授权无需保留额外的凭据。
            if (beforeVersion.HasValue || total == null || keys.Count >= total ||
                !root.TryGetProperty("encryptToken", out var token)) return null;
            _trace.Stage = VerificationStage.Continuation;
            return ReadString(token, 8192);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal static bool TryVersion(JsonElement info, out long version)
    {
        version = -1;
        return info.ValueKind == JsonValueKind.Object && info.TryGetProperty("appKeyVersion", out var field) &&
            field.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
            long.TryParse(field.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out version);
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
        // 预留单个 CRLF，实际限制按解码后的字节数执行。密钥不转换成托管字符串。
        var text = ReadString(field, (limit + 2) / 3 * 4 + 2);
        try
        {
            var value = XiaomiCloudBase64.Normalize(text);
            if (value.IsEmpty || !Base64Url.IsValid(value, out var size) || size > limit) throw InvalidTicket();
            return Base64Url.DecodeFromChars(value);
        }
        finally { Array.Clear(text); }
    }

    private static InvalidDataException InvalidTicket() => new("设备授权数据无效。");

    public void Dispose() => _client.Dispose();
}
