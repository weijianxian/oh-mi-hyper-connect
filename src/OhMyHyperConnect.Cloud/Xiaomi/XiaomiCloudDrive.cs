// 独立实现。云盘 Web 协议参考 Guyuepp/xiaomi-drive-go 0dac45c（MIT，docs/api-notes.md §2、4、5）。
// 扫码、文件保护标记和存储域名另参考 yyckn/mi-cloud-drive 7f012ce 的协议行为。
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive : ICloudDrive, ICloudServices, ICloudDeviceVerification, ICloudNoteExport
{
    private readonly HttpClient _client;
    private readonly XiaomiDriveSessionStore _store;
    private readonly Lock _state = new();
    private readonly SemaphoreSlim _renewal = new(1, 1);
    private readonly SemaphoreSlim _shutdown = new(1, 1);
    private CancellationTokenSource _lifetime = new();
    private TaskCompletionSource? _drained;
    private volatile XiaomiDriveSession? _session;
    private bool _disposed;
    private bool _authorizing;
    private int _active;

    public XiaomiCloudDrive() : this(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OhMyHyperConnect", "Cloud"),
        new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
    {
    }

    internal XiaomiCloudDrive(string directory, HttpMessageHandler handler)
    {
        _store = new XiaomiDriveSessionStore(directory);
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("OhMyHyperConnect/1.0 (Windows)");
    }

    public Task<string?> RestoreAsync(CancellationToken cancellationToken) =>
        ExecuteAsync(RestoreSessionAsync, cancellationToken, authorizing: true);

    private async Task<string?> RestoreSessionAsync(CancellationToken token)
    {
        SetSession(null);
        var saved = await _store.ReadAsync(token).ConfigureAwait(false);
        if (saved is null)
            return null;

        try
        {
            await VerifyAsync(saved, token).ConfigureAwait(false);
            SetSession(saved);
        }
        catch (CloudLoginRequiredException)
        {
            await RenewAsync(saved, token).ConfigureAwait(false);
        }
        catch (CloudEncryptionException error) when (!error.IsUnconfirmed)
        {
            _store.Delete();
            throw;
        }
        return saved.UserId;
    }

    public Task<string> SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(showQrCode);
        return ExecuteAsync(async token =>
        {
            var approved = await ScanAsync(showQrCode, token).ConfigureAwait(false);
            await CommitAsync(approved, token).ConfigureAwait(false);
            return approved.UserId;
        }, cancellationToken, authorizing: true);
    }

    private async Task CommitAsync(XiaomiDriveSession candidate, CancellationToken token,
        XiaomiDriveSession? renewalOf = null)
    {
        await VerifyAsync(candidate, token).ConfigureAwait(false);
        await _store.SaveAsync(candidate, token).ConfigureAwait(false);
        if (renewalOf != null) LinkGallerySearchRenewal(renewalOf, candidate);
        SetSession(candidate);
    }

    private async Task VerifyAsync(XiaomiDriveSession candidate, CancellationToken token)
    {
        candidate.Validate();
        // micloud 的账号级状态不能判断某一份云盘内容是否可读。用当前账号的只读根目录确认授权。
        var root = await CloudDataAsync(ChildrenPath("0", 1, 1), candidate, token).ConfigureAwait(false);
        ValidateRoot(root);
    }

    public Task CheckRootAsync(CancellationToken cancellationToken) =>
        ExecuteAsync(async token =>
        {
            var root = await ReadAsync(ChildrenPath("0", 1, 1), token, isItem: false).ConfigureAwait(false);
            ValidateRoot(root);
            return true;
        }, cancellationToken);

    private static void ValidateRoot(JsonElement root)
    {
        var rows = Records(root, isRoot: true);
        if (rows.EnumerateArray().Any(row => row.ValueKind != JsonValueKind.Object))
            throw InvalidResponse();
    }

    private async Task RenewAsync(XiaomiDriveSession expired, CancellationToken token)
    {
        try
        {
            if (expired.PassToken is null || expired.PassExpires <= DateTimeOffset.UtcNow)
                throw new CloudLoginRequiredException();
            var renewed = await ExchangeAsync(expired, token).ConfigureAwait(false);
            await CommitAsync(renewed, token, renewalOf: expired).ConfigureAwait(false);
        }
        // 恢复时清理不可用的缓存。已登录时保留原授权供重新检查，续期候选仍须通过根目录验证。
        catch (Exception error) when (error is CloudLoginRequiredException ||
            _session == null && error is CloudEncryptionException { IsRoot: true, IsUnconfirmed: false })
        {
            SetSession(null);
            _store.Delete();
            throw;
        }
    }

    // 只重试未返回内容的只读元数据请求。并发失效时只换一次授权。
    private async Task<JsonElement> ReadAsync(string path, CancellationToken token, bool isItem = true)
    {
        async Task<JsonElement> ReadWithSessionAsync(XiaomiDriveSession session)
        {
            try
            {
                return await CloudDataAsync(path, session, token, isItem).ConfigureAwait(false);
            }
            catch (CloudItemAccessException)
            {
                // 条目 403 也可能是凭据过期。根目录可读时保留授权，仅拒绝当前条目。
                await VerifyAsync(session, token).ConfigureAwait(false);
                throw;
            }
        }

        var current = _session ?? throw new CloudLoginRequiredException();
        try
        {
            return await ReadWithSessionAsync(current).ConfigureAwait(false);
        }
        catch (CloudLoginRequiredException)
        {
            await _renewal.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(current, _session))
                    await RenewAsync(current, token).ConfigureAwait(false);
                current = _session ?? throw new CloudLoginRequiredException();
                try
                {
                    return await ReadWithSessionAsync(current).ConfigureAwait(false);
                }
                catch (CloudLoginRequiredException)
                {
                    SetSession(null);
                    _store.Delete();
                    throw;
                }
            }
            finally
            {
                _renewal.Release();
            }
        }
    }

    // 同一账号的多个下载可以并行。切换账号与读取互斥，退出时等待所有流停止写入。
    private async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken caller,
        bool authorizing = false)
    {
        caller.ThrowIfCancellationRequested();
        CancellationTokenSource linked;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_drained is not null || _authorizing || authorizing && _active != 0)
                throw new InvalidOperationException("小米云盘正在处理其他操作，请稍后重试。");
            linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _lifetime.Token);
            _authorizing = authorizing;
            _active++;
        }

        try
        {
            return await operation(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!linked.IsCancellationRequested)
        {
            throw new TimeoutException("小米云盘请求超时，请重试。");
        }
        finally
        {
            linked.Dispose();
            lock (_state)
            {
                _authorizing = false;
                if (--_active == 0)
                    _drained?.TrySetResult();
            }
        }
    }

    public Task SignOutAsync(CancellationToken cancellationToken) => StopAsync(true, cancellationToken);

    public ValueTask DisposeAsync() => new(StopAsync(false, CancellationToken.None));

    private async Task StopAsync(bool signOut, CancellationToken token)
    {
        await _shutdown.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_state)
            {
                if (_disposed)
                    return;
                _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_active == 0)
                    _drained.SetResult();
            }
            try
            {
                await _lifetime.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                await _drained.Task.ConfigureAwait(false);
                SetSession(null);
                _lifetime.Dispose();
                if (signOut)
                {
                    _lifetime = new CancellationTokenSource();
                    _store.Delete();
                }
                else
                {
                    _disposed = true;
                    _client.Dispose();
                    _renewal.Dispose();
                    _verification.Dispose();
                }
            }
        }
        finally
        {
            lock (_state)
                _drained = null;
            _shutdown.Release();
        }
    }
}
