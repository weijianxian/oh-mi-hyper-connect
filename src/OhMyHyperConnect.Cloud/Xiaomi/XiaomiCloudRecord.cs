using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace OhMyHyperConnect.Cloud;

internal sealed class XiaomiCloudRecord : IDisposable
{
    private const int TagSize = XiaomiCloudGcm.TagSize;
    private const int BlockSize = 16;
    private const int EnvelopeOverhead = TagSize + sizeof(uint);
    private static ReadOnlySpan<byte> TextMarker => [1, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 126];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly byte[] _iv = [];
    private readonly byte[] _key = [];
    private readonly IncrementalHash? _encryptedHash;
    private BufferedBlockCipher? _blocks;
    private bool _blocksEnded;
    private bool _disposed;

    internal string? EncryptedSha1 { get; }

    internal static bool Supports(JsonElement info) =>
        XiaomiCloudKeyExchange.TryVersion(info, out _) &&
        DecodedLength(info, "recordIV") is 12 or BlockSize &&
        DecodedLength(info, "encryptedRecordKey") == 32 + EnvelopeOverhead;

    // 媒体使用完整的 CTR 计数器。密钥长度由信封唯一确定，标签和 CRC 必须齐全。
    internal static bool SupportsMedia(JsonElement info) =>
        XiaomiCloudKeyExchange.TryVersion(info, out _) && DecodedLength(info, "recordIV") == BlockSize &&
        IsMediaKeySize(DecodedLength(info, "encryptedRecordKey") - EnvelopeOverhead);

    private static bool IsMediaKeySize(int bytes) => bytes is 16 or 24 or 32;

    // 32 字节记录密钥、认证标签和 CRC 的 Base64 最长 72 个字符，另允许一个行尾。
    private static ReadOnlySpan<char> EncodedField(JsonElement info, string name, Span<char> buffer)
    {
        if (!info.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            JsonMarshal.GetRawUtf8Value(value).Length > buffer.Length * 6 + 2 ||
            value.GetString() is not { } text || !text.AsSpan().TryCopyTo(buffer))
            return [];
        return XiaomiCloudBase64.Normalize(buffer[..text.Length]);
    }

    private static int DecodedLength(JsonElement info, string name)
    {
        var text = EncodedField(info, name, stackalloc char[74]);
        return Base64Url.IsValid(text, out var length) ? length : 0;
    }

    internal XiaomiCloudRecord(JsonElement encryptInfo, ReadOnlySpan<byte> appKey)
    {
        byte[] wrapped = [];
        try
        {
            if (encryptInfo.ValueKind != JsonValueKind.Object || appKey.Length is not (16 or 24 or 32))
                throw InvalidRecord();
            Span<char> buffer = stackalloc char[74];
            _iv = Base64Url.DecodeFromChars(EncodedField(encryptInfo, "recordIV", buffer));
            wrapped = Base64Url.DecodeFromChars(EncodedField(encryptInfo, "encryptedRecordKey", buffer));
            var keySize = wrapped.Length - EnvelopeOverhead;
            if (_iv.Length is not (12 or BlockSize) || !IsMediaKeySize(keySize) ||
                _iv.Length != BlockSize && keySize != 32) throw InvalidRecord();

            // 末尾四字节是记录密钥的 CRC，只有前面的 GCM 标签验证成功后才检查。
            _key = new byte[keySize];
            XiaomiCloudGcm.Decrypt(appKey, _iv, wrapped.AsSpan(..^sizeof(uint)), _key);
            if (Crc32.HashToUInt32(_key) != BinaryPrimitives.ReadUInt32BigEndian(wrapped.AsSpan(^sizeof(uint)..)))
                throw InvalidRecord();

            if (Field(encryptInfo, "encryptedSha1") is { Length: > 0 } hash)
            {
                if (hash.Length != 40 || !hash.All(char.IsAsciiHexDigit)) throw InvalidRecord();
                EncryptedSha1 = hash;
                _encryptedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            }
        }
        catch (Exception error) when (IsRecordError(error))
        {
            Dispose();
            throw InvalidRecord();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapped);
        }
    }

    internal string DecryptText(string value)
    {
        if (_disposed) throw InvalidRecord();
        byte[] packet = [];
        byte[] plaintext = [];
        try
        {
            packet = Decode(value, 4 * 1024 * 1024);
            if (packet.Length < TextMarker.Length + TagSize || !packet.AsSpan().StartsWith(TextMarker))
                throw InvalidRecord();
            plaintext = new byte[packet.Length - TextMarker.Length - TagSize];
            XiaomiCloudGcm.Decrypt(_key, _iv, packet.AsSpan(TextMarker.Length), plaintext);
            return StrictUtf8.GetString(plaintext);
        }
        catch (Exception error) when (IsRecordError(error))
        {
            throw InvalidRecord();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(packet);
        }
    }

    internal byte[] DecryptFile(ReadOnlySpan<byte> ciphertext)
    {
        if (_disposed || _iv.Length != BlockSize || ciphertext.Length > 8 * 1024 * 1024)
            throw InvalidRecord();
        var plaintext = new byte[ciphertext.Length];
        try
        {
            // 缩略图是独立文件，每次都从原始 IV 开始。
            if (CreateCtr().DoFinal(ciphertext, plaintext) != plaintext.Length) throw InvalidRecord();
            return plaintext;
        }
        catch (Exception error) when (IsRecordError(error))
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw InvalidRecord();
        }
    }

    internal void DecryptBlock(Span<byte> data, ReadOnlySpan<byte> storageKey)
    {
        if (_disposed || _blocksEnded || _iv.Length != BlockSize || storageKey.Length > 256)
            throw InvalidRecord();
        try
        {
            // KSS 每块重新初始化，摘要覆盖去掉 KSS 外层后的整份 AES 密文。
            if (!storageKey.IsEmpty)
            {
                var rc4 = new RC4Engine();
                rc4.Init(false, new KeyParameter(storageKey));
                rc4.ProcessBytes(data, data);
            }
            _encryptedHash?.AppendData(data);

            // SIC 使用完整 128 位大端计数器。仅末块可不足一个 AES 分组。
            _blocks ??= CreateCtr();
            _blocksEnded = data.Length % BlockSize != 0;
            var written = _blocksEnded ? _blocks.DoFinal(data, data) : _blocks.ProcessBytes(data, data);
            if (written != data.Length) throw InvalidRecord();
        }
        catch (Exception error) when (IsRecordError(error))
        {
            CryptographicOperations.ZeroMemory(data);
            Dispose();
            throw InvalidRecord();
        }
    }

    internal void VerifyEncryptedHash()
    {
        if (_disposed) throw InvalidRecord();
        if (_encryptedHash is null) return;
        _blocksEnded = true;
        Span<byte> actual = stackalloc byte[SHA1.HashSizeInBytes];
        Span<byte> expected = stackalloc byte[SHA1.HashSizeInBytes];
        try
        {
            _encryptedHash.GetCurrentHash(actual);
            var status = Convert.FromHexString(EncryptedSha1.AsSpan(), expected, out _, out var written);
            if (status != OperationStatus.Done || written != expected.Length ||
                !CryptographicOperations.FixedTimeEquals(actual, expected))
                throw InvalidRecord();
        }
        catch (Exception error) when (IsRecordError(error))
        {
            Dispose();
            throw InvalidRecord();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    private BufferedBlockCipher CreateCtr()
    {
        var cipher = new BufferedBlockCipher(new SicBlockCipher(AesUtilities.CreateEngine()));
        cipher.Init(false, new ParametersWithIV(new KeyParameter(_key), _iv));
        return cipher;
    }

    private static string? Field(JsonElement info, string name)
    {
        if (!info.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null) return null;
        // 最长字段为 72 个 ASCII 字符，允许 JSON 对每个字符使用六字节转义。
        if (field.ValueKind != JsonValueKind.String || JsonMarshal.GetRawUtf8Value(field).Length > 72 * 6 + 2)
            throw InvalidRecord();
        return field.GetString();
    }

    private static byte[] Decode(string? value, int limit)
    {
        if (string.IsNullOrEmpty(value) || value.Length > limit || value.AsSpan().ContainsAny(" \r\n\t%"))
            throw InvalidRecord();
        if (Base64Url.IsValid(value)) return Base64Url.DecodeFromChars(value);
        if (Base64.IsValid(value)) return Convert.FromBase64String(value);
        throw InvalidRecord();
    }

    private static bool IsRecordError(Exception error) => error is CloudContentIntegrityException or InvalidOperationException
        or ArgumentException or FormatException or JsonException or CryptoException or CryptographicException;

    private static CloudContentIntegrityException InvalidRecord() => new();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_key);
        CryptographicOperations.ZeroMemory(_iv);
        _blocks?.Reset();
        _blocks = null;
        _encryptedHash?.Dispose();
    }
}
