using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public enum RemoteFileCategory
{
    Folders,
    Images,
    Videos,
    Documents,
    Audio,
    Archives
}

public enum RemoteFileAccess { WaitingForPhone, ConfirmTrust, OpeningShare }

public sealed class RemoteFileException(string message) : Exception(message);

/// <summary>路径相对本次获准的共享根。下载与进入目录时必须交回原条目。</summary>
public sealed class RemoteFileEntry(string relativePath, bool isFolder, long size, DateTimeOffset? modified)
{
    public string RelativePath { get; } = relativePath;
    public string Name { get; } = relativePath[(relativePath.LastIndexOf('/') + 1)..];
    public bool IsFolder { get; } = isFolder;
    public long Size { get; } = size;
    public DateTimeOffset? Modified { get; } = modified;
}

public sealed record RemoteFileListing(IReadOnlyList<RemoteFileEntry> Entries, int Skipped);

/// <summary>只在当前授权及 browse 回调期间可用。目录由手机返回的条目逐级选择。</summary>
public interface IRemoteFileSource
{
    // 下标只在本次授权内有效，首项为默认共享。分类请求没有共享根参数。
    IReadOnlyList<string> Roots { get; }

    // 文件夹模式只返回直接子项，folder 为 null 表示共享根。分类仅返回默认共享内的文件。
    Task<RemoteFileListing> ListAsync(int rootIndex, RemoteFileEntry? folder, RemoteFileCategory category,
        CancellationToken token);

    // 进度为单个文件累计字节数。校验并无覆盖提交后返回实际完整路径。
    // 手机单项拒绝用 RemoteFileException 表示，保存目录不可写用 UnauthorizedAccessException 表示。
    Task<string> DownloadAsync(int rootIndex, RemoteFileEntry file, string directory, IProgress<long> progress,
        CancellationToken token);
}

public interface IRemoteFileTransport
{
    Task RunRemoteFilesAsync(TransferDevice device, IProgress<RemoteFileAccess> progress,
        Func<IRemoteFileSource, CancellationToken, Task> browse, CancellationToken cancellationToken);
}
