using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace OhMyHyperConnect.Cloud;

// 票据和记录均使用 128 位标签。兼容小米记录的 16 字节 IV，完整验证标签后才交付明文。
internal static class XiaomiCloudGcm
{
    internal const int TagSize = 16;

    internal static void Decrypt(ReadOnlySpan<byte> key, byte[] iv, ReadOnlySpan<byte> packet,
        Span<byte> plaintext, byte[]? additionalData = null)
    {
        if (iv.Length is not (12 or 16) || packet.Length != plaintext.Length + TagSize)
            throw new CryptographicException();
        var cipher = new GcmBlockCipher(AesUtilities.CreateEngine());
        try
        {
            cipher.Init(false, new AeadParameters(new KeyParameter(key), TagSize * 8, iv, additionalData));
            var written = cipher.ProcessBytes(packet, plaintext);
            written += cipher.DoFinal(plaintext[written..]);
            if (written != plaintext.Length) throw new CryptographicException();
        }
        catch (CryptoException)
        {
            throw new CryptographicException();
        }
        finally { cipher.Reset(); }
    }
}
