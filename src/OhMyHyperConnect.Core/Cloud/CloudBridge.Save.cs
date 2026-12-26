using System.Security.Cryptography;

namespace OhMyHyperConnect.Core.Cloud;

/// <summary>在目标目录独占临时文件。提交只做无覆盖重命名，未提交时释放即清理。</summary>
public interface ICloudFileSave : IAsyncDisposable
{
    Stream Content { get; }
    void Commit(CancellationToken token);
}

public delegate ICloudFileSave CreateCloudFileSave(string path, string syncRoot, CancellationToken token);

public sealed partial class CloudBridge
{
    private CancellationTokenSource? _fileSave;
    private Task? _fileSaveCancellation;

    // RunAsync 串行执行另存，后台占位符下载则可能同时发现撤权。锁内只发起一次取消。
    private void CancelFileSave() => _fileSaveCancellation ??= _fileSave?.CancelAsync();

    public Task SaveFileAsync(CloudFileListing listing, CloudEntry entry, string path,
        CreateCloudFileSave create, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 列表由快照生成且只读。同名、同 ID 或 record 值相等的副本都不能代替原条目。
        if (entry.Item.IsFolder || !listing.Entries.Contains(entry, ReferenceEqualityComparer.Instance))
            throw new CloudItemAccessException();
        CancellationToken requests;
        lock (_gate)
        {
            RequireAccess();
            requests = _requests.Token;
        }

        return RunAsync(async token =>
        {
            var session = _session ?? throw new CloudItemAccessException();
            var connection = _connection ?? throw new CloudItemAccessException();
            using var request = session.Link(token);
            var ct = request.Token;
            lock (_gate)
            {
                // 选择位置或排队期间可能刷新、撤权，甚至重新登录同一账号。
                requests.ThrowIfCancellationRequested();
                RequireAccess();
                _fileSave = request;
            }
            try
            {
                ct.ThrowIfCancellationRequested();
                var expected = entry.Item.Sha1;
                // 空文件的列表可能省略摘要，仍须由下载适配器复核详情、权限和下载清单。
                if (expected == null && entry.Item.Size == 0)
                    expected = Convert.ToHexString(SHA1.HashData(ReadOnlySpan<byte>.Empty));
                if (expected is not { Length: 40 } || !expected.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("云端文件缺少有效的 SHA-1 校验信息。");

                await using var save = create(path, connection.Root, ct);
                var content = save.Content;
                await connection.DownloadAsync(entry.Item, content, ct).ConfigureAwait(false);
                await content.FlushAsync(ct).ConfigureAwait(false);
                if (content.Length != entry.Item.Size) throw new InvalidDataException("云盘下载长度不符。");
                content.Position = 0;
                var digest = await SHA1.HashDataAsync(content, ct).ConfigureAwait(false);
                if (content.Position != entry.Item.Size ||
                    !Convert.ToHexString(digest).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("云盘文件校验失败。");

                lock (_gate)
                {
                    // 和断开、后台撤权串行。提交后即使收到取消，也保留并报告已保存的文件。
                    requests.ThrowIfCancellationRequested();
                    cancellationToken.ThrowIfCancellationRequested();
                    ct.ThrowIfCancellationRequested();
                    RequireAccess();
                    save.Commit(ct);
                }
            }
            finally
            {
                Task? cancelled;
                lock (_gate)
                {
                    _fileSave = null;
                    cancelled = _fileSaveCancellation;
                    _fileSaveCancellation = null;
                }
                if (cancelled != null) await cancelled.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }, cancellationToken);

        void RequireAccess()
        {
            if (_catalog.IsRootProtected) throw new CloudEncryptionException(isRoot: true);
            if (ActiveSnapshot == null || !ReferenceEquals(listing.Version, _fileVersion) ||
                _deniedDownloads.Contains(entry.Item.Id))
                throw new CloudItemAccessException();
        }
    }
}
