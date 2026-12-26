using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Hyperclix.Proto.Features;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>地址取自 Lyra 已认证的对端，端口、共享名和临时凭据取自手机的本次授权。</summary>
internal sealed class XiaomiRemoteFileShare(IPAddress localIp, IPAddress address, XiaomiRemoteFileGrant grant) : IDisposable
{
    private SmbReadProcess? _reader;
    private sealed record DirectoryEntry(string Name, bool Folder, long Size, DateTimeOffset? Modified);

    internal IReadOnlyList<string> Roots => grant.Roots;

    // RemoteFileBrowser 串行调用。中断或超时后只在用户再次请求读取时重建工具进程。
    private SmbReadProcess GetReader(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_reader is { IsReady: true }) return _reader;
        Dispose();
        // SMB 工具自行通过 Windows 路由连接。包括中断后的重连，交付授权前先核对认证地址对。
        if (!localIp.Equals(XiaomiLyraDiscovery.FindLocalIp(address)))
            throw new RemoteFileException("手机文件的网络连接已变化，请重新连接设备后再打开。");
        token.ThrowIfCancellationRequested();
        var reader = new SmbReadProcess();
        try
        {
            reader.Connect(address, grant, token);
            _reader = reader;
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    private string Root(int index) =>
        index >= 0 && index < Roots.Count ? Roots[index] : throw new InvalidDataException();

    internal void UseRoot(int rootIndex, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var reader = GetReader(timeout.Token);
        try
        {
            reader.Send(new { command = "open", share = Root(rootIndex), path = "" }, timeout.Token);
            if (reader.Receive(timeout.Token).Length != 0) throw new InvalidDataException();
        }
        finally { CloseIncomplete(); }
    }

    internal RemoteFileListing List(int rootIndex, RemoteFileEntry? folder, CancellationToken token)
    {
        string path = folder?.RelativePath ?? "";
        if (path.Length != 0 && !RemoteFilePath.ValidPath(path)) throw new InvalidDataException();
        if (path.Count(c => c == '/') >= 127)
            throw new RemoteFileException("此目录层级过深，请按分类浏览。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var reader = GetReader(timeout.Token);
        try
        {
            reader.Send(new { command = "list", share = Root(rootIndex), path }, timeout.Token);
            var entries = new List<RemoteFileEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int skipped = 0;
            long pathCharacters = 0;
            while (reader.Receive(timeout.Token) is { Length: > 0 } data)
            {
                if (entries.Count + skipped >= 100_000 || data.Length > 4096)
                    throw new RemoteFileException("此目录项目过多或无效，请按分类浏览。");
                var item = JsonSerializer.Deserialize<DirectoryEntry>(data);
                if (item == null || !RemoteFilePath.ValidName(item.Name) || item.Size < 0 || !seen.Add(item.Name))
                {
                    skipped++;
                    continue;
                }
                string relative = path.Length == 0 ? item.Name : $"{path}/{item.Name}";
                if (relative.Length > 4096)
                {
                    skipped++;
                    continue;
                }
                pathCharacters += relative.Length;
                if (pathCharacters > 16 * 1024 * 1024)
                    throw new RemoteFileException("此目录项目过多，请按分类浏览。");
                entries.Add(new RemoteFileEntry(relative, item.Folder, item.Folder ? 0 : item.Size, item.Modified));
            }
            var sorted = entries.OrderByDescending(item => item.IsFolder)
                .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            return new RemoteFileListing(Array.AsReadOnly(sorted), skipped);
        }
        finally { CloseIncomplete(); }
    }

    private SmbReadProcess BeginRead(int rootIndex, RemoteFileEntry entry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (entry.IsFolder || entry.Size < 0 || !RemoteFilePath.ValidPath(entry.RelativePath))
            throw new InvalidDataException();
        var reader = GetReader(token);
        reader.Send(new
        {
            command = "read", share = Root(rootIndex), path = entry.RelativePath,
            size = entry.Size, modified = entry.Modified?.ToUnixTimeSeconds()
        }, token);
        return reader;
    }

    private static byte[] ReadBlock(SmbReadProcess reader, long remaining, CancellationToken token)
    {
        var bytes = reader.Receive(token);
        if (bytes.Length > remaining || bytes.Length == 0 && remaining != 0)
            throw new InvalidDataException();
        return bytes;
    }

    internal int ReadPreview(int rootIndex, RemoteFileEntry entry, Memory<byte> destination, CancellationToken token)
    {
        if (entry.Size != destination.Length || destination.Length > RemoteFilePreview.MaxImageBytes)
            throw new InvalidDataException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var reader = BeginRead(rootIndex, entry, timeout.Token);
            int offset = 0;
            // 收齐预期字节后仍须读取结束帧，工具进程此时才完成第二次大小和时间核验。
            while (ReadBlock(reader, destination.Length - offset, timeout.Token) is { Length: > 0 } block)
            {
                block.AsSpan().CopyTo(destination.Span[offset..]);
                offset += block.Length;
                Array.Clear(block);
            }
            timeout.Token.ThrowIfCancellationRequested();
            return offset;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            timeout.Token.ThrowIfCancellationRequested();
            throw new RemoteFileException("无法读取手机文件，请检查连接和访问权限后重试。");
        }
        finally { CloseIncomplete(); }
    }

    internal async Task<string> DownloadAsync(int rootIndex, RemoteFileEntry entry, string directory,
        IProgress<long> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var target = new IncomingFile(new WireFileInfo
        {
            Name = entry.Name, Size = (ulong)entry.Size, Id = Guid.NewGuid().ToString("N")
        });
        int stream = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        long offset = 0;
        long reportedAt = 0;
        SmbReadProcess reader;
        try
        {
            reader = BeginRead(rootIndex, entry, token);
            return await target.SaveAsync(directory, stream, ReadAsync, Report, () => { }, token);
        }
        finally { CloseIncomplete(); }

        ValueTask<XiaomiFileChunk> ReadAsync(CancellationToken cancellationToken)
        {
            var bytes = ReadBlock(reader, entry.Size - offset, cancellationToken);
            var chunk = new XiaomiFileChunk(stream, offset, bytes);
            offset += bytes.Length;
            return ValueTask.FromResult(chunk);
        }

        void Report(int _)
        {
            if (offset != entry.Size && Environment.TickCount64 - reportedAt < 120) return;
            reportedAt = Environment.TickCount64;
            progress.Report(offset);
        }
    }

    private void CloseIncomplete()
    {
        if (_reader is { IsReady: false }) Dispose();
    }

    public void Dispose()
    {
        var reader = _reader;
        _reader = null;
        reader?.Dispose();
    }
}
