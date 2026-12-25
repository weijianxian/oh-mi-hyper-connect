// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client).
using System.Security.Cryptography;

namespace OhMyHyperConnect.Transfer.Protocol;

internal static class XiaomiLyraCrypto
{
    internal static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);
        return nonce.Concat(ciphertext).Concat(tag).ToArray();
    }

    internal static byte[] Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 28)
            throw new InvalidDataException("Xiaomi encrypted packet is truncated");
        var nonce = packet[..12];
        var tagOffset = packet.Length - 16;
        var plaintext = new byte[tagOffset - 12];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, packet[12..tagOffset], packet[tagOffset..], plaintext);
        return plaintext;
    }

    internal static byte[] Hkdf(
        ReadOnlySpan<byte> shared, ReadOnlySpan<byte> info, ReadOnlySpan<byte> salt)
    {
        return HKDF.DeriveKey(
            HashAlgorithmName.SHA256, shared.ToArray(), 32, salt.ToArray(), info.ToArray());
    }
}
