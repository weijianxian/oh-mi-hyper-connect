using System.Security.Cryptography;
using System.Text.Json;

namespace OhMyHyperConnect.Cloud;

/// <summary>云盘会话和用户选择各自使用独立的 DPAPI 用途，原子替换完整记录。</summary>
internal sealed class ProtectedCloudFile<T>(string directory, string fileName, byte[] purpose, int maxBytes)
    where T : class
{
    private readonly string _path = Path.Combine(directory, fileName);

    internal async Task<T?> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await using var input = new FileStream(_path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            if (input.Length <= 0 || input.Length > maxBytes)
                throw new InvalidDataException("本地云盘记录大小无效。");

            var encrypted = new byte[input.Length];
            await input.ReadExactlyAsync(encrypted, token).ConfigureAwait(false);
            var raw = ProtectedData.Unprotect(encrypted, DataProtectionScope.CurrentUser, purpose);
            try
            {
                return JsonSerializer.Deserialize<T>(raw) ?? throw new JsonException();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(raw);
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is CryptographicException or JsonException or EndOfStreamException)
        {
            throw new InvalidDataException("本地云盘记录已损坏或不属于当前用户。");
        }
    }

    internal async Task SaveAsync(T value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var raw = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] encrypted;
        try
        {
            encrypted = ProtectedData.Protect(raw, DataProtectionScope.CurrentUser, purpose);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
        if (encrypted.Length > maxBytes) throw new InvalidDataException("本地云盘记录过大。");

        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(encrypted, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal void Delete()
    {
        try { File.Delete(_path); }
        catch (DirectoryNotFoundException) { }
    }
}
