// SPDX-License-Identifier: GPL-2.0-only
// Adapted 2026-12-25 from GeekFusion/nekodrop 90d1c6c (app/client/XiaomiLyraIdentity.cs).
// 共用账号和二级证书，完整会话仅保留局域网认证所需的材料。
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Transfer;

internal sealed record XiaomiSession(
    string Uid, string Issuer, XiaomiDeviceIdentity Sender, XiaomiDeviceIdentity Receiver) : IDisposable
{
    internal XiaomiLyraAccount Open(string directory, bool receive) =>
        XiaomiLyraAccount.Open(directory, Uid, Issuer, receive ? Receiver : Sender, receive);

    public void Dispose()
    {
        Sender.Dispose();
        Receiver.Dispose();
    }
}

internal static class XiaomiSessionProtection
{
    private static readonly JsonSerializerOptions Options = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    internal static byte[] Protect<T>(T value)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        try
        {
            return ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal static T Unprotect<T>(byte[] encrypted) where T : class
    {
        var clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<T>(clear, Options)
                ?? throw new InvalidDataException("本地小米会话为空。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }
}
