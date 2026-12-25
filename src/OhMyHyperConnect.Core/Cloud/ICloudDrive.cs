namespace OhMyHyperConnect.Core.Cloud;

public sealed record CloudItem(
    string Id, string Name, bool IsFolder, long Size, string? Sha1, DateTimeOffset? Modified,
    string? Revision = null);

/// <summary>一层目录的全部可读条目。受保护的文件夹只计自身，不枚举其内容。</summary>
public sealed record CloudDirectoryListing(IReadOnlyList<CloudItem> Items, int ProtectedCount = 0);

public sealed class CloudLoginRequiredException() : Exception("云盘授权已失效，请重新扫码登录。");

public sealed class CloudItemAccessException() : UnauthorizedAccessException("当前账号无法读取此云盘条目。");

public sealed class CloudEncryptionException(bool isUnconfirmed = false, bool isRoot = false)
    : NotSupportedException(isUnconfirmed
        ? "暂时无法确认云盘返回的加密状态，请稍后重试。"
        : "此内容受保护，请在小米云服务中查看。")
{
    public bool IsUnconfirmed { get; } = isUnconfirmed;
    public bool IsRoot { get; } = isRoot;
}

/// <summary>独立的云盘授权。账号标识只用于隔离本地目录和状态。</summary>
public interface ICloudDrive : IAsyncDisposable
{
    Task<string?> RestoreAsync(CancellationToken cancellationToken);
    Task<string> SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken cancellationToken);
    Task SignOutAsync(CancellationToken cancellationToken);

    /// <summary>只复核当前授权的根目录访问状态，不创建本地连接。</summary>
    Task CheckRootAsync(CancellationToken cancellationToken) => ListAsync(null, cancellationToken);

    /// <summary>读取完整分页。根目录使用 null，单个子目录受限时抛出 CloudItemAccessException。分页失败不得返回部分结果。</summary>
    Task<CloudDirectoryListing> ListAsync(string? parentId, CancellationToken cancellationToken);
    Task DownloadAsync(CloudItem item, Stream destination, CancellationToken cancellationToken);
}
