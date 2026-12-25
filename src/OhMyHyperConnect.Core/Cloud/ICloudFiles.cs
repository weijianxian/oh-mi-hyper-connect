namespace OhMyHyperConnect.Core.Cloud;

public sealed record CloudEntry(string RelativePath, CloudItem Item)
{
    internal const int MaxNameLength = 255;

    public static string CopyName(string name, int index)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(index);
        var suffix = $" ({index})";
        var extension = Path.GetExtension(name);
        if (extension.Length == name.Length || extension.Length + suffix.Length >= MaxNameLength)
            extension = "";
        var length = Math.Min(name.Length - extension.Length, MaxNameLength - extension.Length - suffix.Length);
        if (char.IsHighSurrogate(name[length - 1])) length--;
        return name[..length] + suffix + extension;
    }

    // 快照生成与本地写入都按 Windows 路径段规则校验，避免不同平台的无效字符集合有差异。
    public static bool IsValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name[^1] is ' ' or '.' ||
            name.AsSpan().ContainsAny("<>:\"/\\|?*") || name.Any(char.IsControl) ||
            name.Any(c => c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
            return false;

        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3]));
    }
}

public sealed record CloudBridgeStatus(
    bool IsSignedIn, bool IsConnected, string? RootPath, int ItemCount, int ProtectedCount = 0,
    bool IsRootProtected = false);

/// <summary>仅传递用户可处理的目录冲突及修复提示，不包含凭据或底层异常。</summary>
public sealed class CloudFolderException(string message) : IOException(message);

/// <summary>将云端快照映射到 Windows 同步根。文件内容由系统请求时才下载。</summary>
public interface ICloudFiles : IAsyncDisposable
{
    Task ConnectAsync(string rootPath, string accountId, Func<CloudItem, Stream, CancellationToken, Task> download,
        CancellationToken cancellationToken);
    /// <summary>只允许对完整可见的快照清理缺席的在线占位符。</summary>
    Task ApplyAsync(CloudSnapshot snapshot, CancellationToken cancellationToken);
    /// <summary>在系统文件管理器中打开当前同步根的导航入口。</summary>
    Task OpenFolderAsync(CancellationToken cancellationToken);
    /// <summary>关闭本次失败的连接，仅撤销此次尝试新建的注册。</summary>
    Task RollbackAsync(CancellationToken cancellationToken) => DisconnectAsync(true, cancellationToken);
    Task DisconnectAsync(bool unregister, CancellationToken cancellationToken);
}

public interface ICloudLocationStore
{
    Task<string?> LoadAsync(string accountId, CancellationToken cancellationToken);
    Task SaveAsync(string accountId, string? folder, CancellationToken cancellationToken);
}
