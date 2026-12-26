namespace OhMyHyperConnect.Core.Cloud;

/// <summary>管理独立的云盘登录和同步根。状态只在相应操作完成后发布。</summary>
public sealed partial class CloudBridge(ICloudDrive drive, ICloudFiles files, ICloudLocationStore locations)
    : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _operations = new(1, 1);
    private CancellationTokenSource _requests = new();
    private Task? _shutdown;
    private LoginSession? _session;
    private string? _pendingForget;
    private Connection? _connection;
    private readonly HashSet<string> _deniedDownloads = new(StringComparer.Ordinal);
    private CloudBridgeStatus _catalog = new(false, false, null, 0);
    private CloudSnapshot? _snapshot;
    private object _fileVersion = new();

    public CloudBridgeStatus Status
    {
        get
        {
            lock (_gate)
            {
                var denied = _deniedDownloads.Count;
                return denied == 0 ? _catalog : _catalog with
                {
                    ItemCount = _catalog.ItemCount - denied,
                    ProtectedCount = _catalog.ProtectedCount + denied
                };
            }
        }
        private set
        {
            lock (_gate)
            {
                _catalog = value;
                _deniedDownloads.Clear();
                _snapshot = null;
            }
        }
    }

    public event Action? AuthorizationExpired;
    public event Action? ItemAccessChanged;

    // 单项拒绝可能让 Status 返回副本。复核根目录时须以原始快照的引用判断请求是否过期。
    internal CloudBridgeStatus CatalogSnapshot
    {
        get { lock (_gate) return _catalog; }
    }

    /// <summary>随本次云服务授权创建，浏览内容无需连接本地同步目录。</summary>
    public CloudLibrary? Library
    {
        get { lock (_gate) return _session?.Library; }
    }

    public bool SupportsQuota => drive is ICloudQuota;

    public async Task<CloudQuota> GetQuotaAsync(CancellationToken cancellationToken)
    {
        if (drive is not ICloudQuota provider) throw new NotSupportedException();
        LoginSession session;
        lock (_gate) session = _session ?? throw new CloudLoginRequiredException();
        CloudQuota? result = null;
        await RunAsync(async token =>
        {
            // 排队期间即使重新登录同一账号，也不能沿用上次授权发起的请求。
            if (!ReferenceEquals(session, _session)) throw new OperationCanceledException();
            if (Status.IsRootProtected) throw new CloudEncryptionException(isRoot: true);
            using var request = session.Link(token);
            result = await provider.GetQuotaAsync(request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
        }, cancellationToken).ConfigureAwait(false);
        return result ?? throw new InvalidDataException();
    }

    private CloudSnapshot? ActiveSnapshot =>
        _shutdown == null && _session is { Expired.IsCancellationRequested: false } ? _snapshot : null;

    public bool HasSnapshot
    {
        get { lock (_gate) return ActiveSnapshot != null; }
    }

    public bool IsCurrent(CloudFileListing listing)
    {
        lock (_gate) return ActiveSnapshot != null && ReferenceEquals(listing.Version, _fileVersion);
    }

    /// <summary>在当前快照中浏览或全盘查找。locate 表示返回目标所在目录并选中该项。</summary>
    public CloudFileListing BrowseFiles(CloudEntry? target, bool locate, string query, CancellationToken cancellationToken)
    {
        CloudSnapshot snapshot;
        HashSet<string>? denied;
        object version;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            snapshot = ActiveSnapshot ?? throw new CloudItemAccessException();
            version = _fileVersion;
            denied = _deniedDownloads.Count == 0 ? null : new(_deniedDownloads, StringComparer.Ordinal);
        }
        var listing = snapshot.Browse(version, denied, target, locate, query, cancellationToken);
        if (!IsCurrent(listing)) throw new CloudItemAccessException();
        return listing;
    }

    private void ReportAccess(CloudBridgeStatus catalog, string id, bool denied)
    {
        lock (_gate)
        {
            // 在途下载返回时，另一个请求可能刚确认根目录已受保护。
            if (!denied && _catalog.IsRootProtected) throw new CloudEncryptionException(isRoot: true);
            // 有些文件只在请求下载时才报告保护状态。按当前快照和文件 ID 去重。
            if (!catalog.IsConnected || !ReferenceEquals(catalog, _catalog)) return;
            var changed = denied ? _deniedDownloads.Add(id) : _deniedDownloads.Remove(id);
            if (!changed) return;
            _fileVersion = new();
            CancelFileSave();
        }
        ItemAccessChanged?.Invoke();
    }

    internal void ReportRootProtection(CloudBridgeStatus? catalog = null)
    {
        lock (_gate)
        {
            // 后台复核可能晚于刷新或切换账号。只暂停发起请求的快照，保留已有的单项计数。
            if (_catalog.IsRootProtected || catalog != null && !ReferenceEquals(catalog, _catalog)) return;
            _catalog = _catalog with { IsRootProtected = true };
            _snapshot = null;
            CancelFileSave();
        }
        ItemAccessChanged?.Invoke();
    }

    public Task RestoreAsync(CancellationToken cancellationToken) =>
        RunAsync(token => LoginAsync(null, token), cancellationToken);

    public Task SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(showQrCode);
        return RunAsync(token => LoginAsync(showQrCode, token), cancellationToken);
    }

    public Task ConnectAsync(string folder, CancellationToken cancellationToken) =>
        RunAsync(token => ConnectCoreAsync(folder, remember: true, token), cancellationToken);

    public Task RecheckRootAsync(CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            var session = _session ?? throw new CloudLoginRequiredException();
            if (Status.IsConnected) throw new InvalidOperationException("已连接的云盘请刷新文件列表。");
            using var request = session.Link(token);
            await drive.CheckRootAsync(request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
            Status = Status with { IsRootProtected = false };
        }, cancellationToken);

    public Task OpenFolderAsync(CancellationToken cancellationToken) =>
        RunAsync(token =>
        {
            if (!Status.IsConnected) throw new InvalidOperationException("请先连接云盘目录。");
            return files.OpenFolderAsync(token);
        }, cancellationToken);

    public Task RefreshAsync(CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            var session = _session ?? throw new CloudLoginRequiredException();
            if (Status.RootPath is not { } root || _connection == null)
                throw new InvalidOperationException("请先连接云盘目录。");
            using var request = session.Link(token);
            // 已连接时只有完整应用新快照，才能同时恢复按需读取和更新条目计数。
            var snapshot = await ApplySnapshotAsync(root, request.Token).ConfigureAwait(false);
            PublishSnapshot(root, snapshot);
        }, cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken) =>
        StopAsync(DisconnectAndForgetAsync, cancellationToken);

    public Task SignOutAsync(CancellationToken cancellationToken) =>
        StopAsync(SignOutCoreAsync, cancellationToken);

    private async Task LoginAsync(Func<ReadOnlyMemory<byte>, Task>? showQrCode, CancellationToken token)
    {
        // 授权适配器切换账号前，旧连接的所有下载都必须退出。
        if (showQrCode != null || _connection?.CanResume != true)
            await DetachAsync(unregister: true).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await SetAccountAsync(null).ConfigureAwait(false);
        var account = showQrCode == null
            ? await drive.RestoreAsync(token).ConfigureAwait(false)
            : await drive.SignInAsync(showQrCode, token).ConfigureAwait(false);
        if (account == null && showQrCode == null) return;
        if (string.IsNullOrWhiteSpace(account) || account.Contains('\0')) throw new CloudLoginRequiredException();
        await SetAccountAsync(account).ConfigureAwait(false);
        if (showQrCode != null) return;

        token.ThrowIfCancellationRequested();
        var folder = await locations.LoadAsync(account, token).ConfigureAwait(false);
        if (folder != null) await ConnectCoreAsync(folder, remember: false, token).ConfigureAwait(false);
    }

    private async Task SetAccountAsync(string? accountId)
    {
        if (_session?.Library is { } previous)
            await previous.StopAsync().ConfigureAwait(false);
        _session?.Expired.Dispose();
        var session = accountId == null ? null : new LoginSession(accountId);
        if (session != null && drive is ICloudServices services)
            session.Library = new CloudLibrary(this, services, session.Expired.Token, () => ReportExpiration(session));
        lock (_gate)
        {
            _session = session;
            Status = new(accountId != null, false, null, 0);
        }
    }

    private void ReportExpiration(LoginSession session)
    {
        lock (_gate)
        {
            if (_session == session && !session.Expired.IsCancellationRequested && _shutdown == null)
                _ = ExpireAsync(session);
        }
    }

    private async Task ConnectCoreAsync(string folder, bool remember, CancellationToken cancellationToken)
    {
        var session = _session ?? throw new CloudLoginRequiredException();
        using var request = session.Link(cancellationToken);
        var token = request.Token;
        token.ThrowIfCancellationRequested();
        var root = CloudSnapshot.RootPath(folder, session.AccountId);
        if (string.Equals(Status.RootPath, root, StringComparison.OrdinalIgnoreCase)) return;
        var resume = _connection is { CanResume: true } previous &&
            string.Equals(previous.Root, root, StringComparison.OrdinalIgnoreCase);
        if (!resume) await DetachAsync(unregister: true).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        // 手动首次连接在提交前只能撤销本次新建的注册。恢复失败则挂起原有注册。
        var connection = new Connection(this, drive, session, root)
        {
            PendingRemoval = remember && !resume ? Removal.Rollback : null
        };
        _connection = connection;
        try
        {
            await files.ConnectAsync(root, session.AccountId, connection.DownloadAsync, token).ConfigureAwait(false);
            var snapshot = await ApplySnapshotAsync(root, token).ConfigureAwait(false);
            if (remember) await locations.SaveAsync(session.AccountId, folder, token).ConfigureAwait(false);
            connection.PendingRemoval = null;
            PublishSnapshot(root, snapshot);
        }
        catch (Exception error) when (error is not CloudLoginRequiredException)
        {
            await DetachAsync(unregister: false).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<CloudSnapshot> ApplySnapshotAsync(string root, CancellationToken token)
    {
        // 枚举和本地应用都可能中途发现撤权。失败或取消时不能再用旧目录查找文件。
        lock (_gate) _snapshot = null;
        var snapshot = await CloudSnapshot.ReadAsync(drive, root, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await files.ApplyAsync(snapshot, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return snapshot;
    }

    private void PublishSnapshot(string root, CloudSnapshot snapshot)
    {
        lock (_gate)
        {
            Status = new(true, true, root, snapshot.Entries.Count, snapshot.ProtectedCount);
            _snapshot = snapshot;
            _fileVersion = new();
        }
    }

    private async Task DetachAsync(bool unregister)
    {
        if (_connection == null || (_connection.CanResume && !unregister)) return;
        Status = new(_session != null, false, null, 0, IsRootProtected: Status.IsRootProtected);
        if (unregister) _connection.PendingRemoval ??= Removal.Unregister;
        try
        {
            await _connection.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            // 清理失败后重试原操作，不能把回滚升级为注销已有目录。
            if (_connection.PendingRemoval == Removal.Rollback)
                await files.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            else
                await files.DisconnectAsync(_connection.PendingRemoval == Removal.Unregister, CancellationToken.None)
                    .ConfigureAwait(false);
            if (_connection.PendingRemoval != null) _connection = null;
            else _connection.Suspended = true;
        }
    }

    private async Task ForgetPendingAsync()
    {
        if (_pendingForget == null) return;
        await locations.SaveAsync(_pendingForget, null, CancellationToken.None).ConfigureAwait(false);
        _pendingForget = null;
    }

    private Task DisconnectAndForgetAsync()
    {
        // 明确断开后，即使系统注销失败也要撤销自动连接。存储失败则在重试或关闭时补做。
        _pendingForget ??= _session?.AccountId;
        return CleanupAsync(unregister: true);
    }

    private async Task CleanupAsync(bool unregister)
    {
        try
        {
            await DetachAsync(unregister).ConfigureAwait(false);
        }
        finally
        {
            await ForgetPendingAsync().ConfigureAwait(false);
        }
    }

    private async Task SignOutCoreAsync()
    {
        try
        {
            await DisconnectAndForgetAsync().ConfigureAwait(false);
        }
        finally
        {
            await SetAccountAsync(null).ConfigureAwait(false);
            await drive.SignOutAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
    {
        CancellationTokenSource request;
        CancellationToken requests;
        Task entered;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            requests = _requests.Token;
            request = CancellationTokenSource.CreateLinkedTokenSource(requests, cancellationToken);
            entered = _operations.WaitAsync(request.Token);
        }

        using (request)
        {
            await entered.ConfigureAwait(false);
            try
            {
                requests.ThrowIfCancellationRequested();
                await ForgetPendingAsync().ConfigureAwait(false);
                request.Token.ThrowIfCancellationRequested();
                await operation(request.Token).ConfigureAwait(false);
            }
            catch (CloudEncryptionException error) when (error.IsRoot && !error.IsUnconfirmed)
            {
                ReportRootProtection();
                throw;
            }
            catch (CloudLoginRequiredException) when (_session != null)
            {
                await SignOutCoreAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                _operations.Release();
            }
        }
    }

    private Task StopAsync(Func<Task> cleanup, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            return InterruptAsync(cleanup);
        }
    }

    // 在同一把锁下取消运行中和排队的旧请求并排入清理。后来的请求只能在清理结束后执行。
    private async Task InterruptAsync(Func<Task> cleanup)
    {
        using var previous = _requests;
        _requests = new();
        var cancelled = previous.CancelAsync();
        await _operations.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            try { await cancelled.ConfigureAwait(false); }
            finally { await cleanup().ConfigureAwait(false); }
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task ExpireAsync(LoginSession session)
    {
        // 只中断使用这份凭据的操作。已排队的扫码登录可能先完成，甚至再次登录同一账号。
        var cancelled = session.Expired.CancelAsync();
        await _operations.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            await cancelled.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // 刷新可能已经签退。即使注销目录失败，也要在签退结束后通知界面。
            if (_session == session)
                await SignOutCoreAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            else if (_session != null) return;
        }
        finally
        {
            _operations.Release();
        }
        AuthorizationExpired?.Invoke();
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_shutdown ??= InterruptAsync(DisposeCoreAsync));
    }

    private async Task DisposeCoreAsync()
    {
        _requests.Dispose();
        try
        {
            await CleanupAsync(unregister: false).ConfigureAwait(false);
        }
        finally
        {
            await SetAccountAsync(null).ConfigureAwait(false);
            try { await files.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                _connection = null;
                await drive.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class LoginSession(string accountId)
    {
        internal string AccountId { get; } = accountId;
        internal CancellationTokenSource Expired { get; } = new();
        internal CloudLibrary? Library { get; set; }

        internal CancellationTokenSource Link(CancellationToken token) =>
            CancellationTokenSource.CreateLinkedTokenSource(token, Expired.Token);
    }

    private enum Removal { Rollback, Unregister }

    private sealed class Connection(CloudBridge owner, ICloudDrive cloud, LoginSession session, string root)
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _downloads;
        private bool _closing;
        internal string Root { get; } = root;
        internal bool Suspended { get; set; }
        internal Removal? PendingRemoval { get; set; }
        internal bool CanResume => Suspended && PendingRemoval == null;

        internal async Task DownloadAsync(CloudItem item, Stream destination, CancellationToken cancellationToken)
        {
            CloudBridgeStatus catalog;
            lock (owner._gate)
            {
                if (_closing || session.Expired.IsCancellationRequested) throw new OperationCanceledException();
                catalog = owner._catalog;
                if (catalog.IsRootProtected) throw new CloudEncryptionException(isRoot: true);
                _downloads++;
            }
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
                request.Token.ThrowIfCancellationRequested();
                await cloud.DownloadAsync(item, destination, request.Token).ConfigureAwait(false);
                request.Token.ThrowIfCancellationRequested();
                owner.ReportAccess(catalog, item.Id, denied: false);
            }
            catch (CloudEncryptionException error) when (error.IsRoot && !error.IsUnconfirmed)
            {
                owner.ReportRootProtection(catalog);
                throw;
            }
            catch (Exception error) when (error is CloudItemAccessException or
                CloudEncryptionException { IsRoot: false, IsUnconfirmed: false })
            {
                owner.ReportAccess(catalog, item.Id, denied: true);
                throw;
            }
            catch (CloudLoginRequiredException)
            {
                lock (owner._gate)
                {
                    // 适配器断开时也要等待此回调返回，在队列中处理失效，避免相互等待。
                    if (!_closing) owner.ReportExpiration(session);
                }
                throw;
            }
            finally
            {
                lock (owner._gate)
                {
                    if (--_downloads == 0 && _closing) _drained.TrySetResult();
                }
            }
        }

        internal async Task StopAsync()
        {
            lock (owner._gate)
            {
                if (_closing) return;
                _closing = true;
                if (_downloads == 0) _drained.TrySetResult();
            }
            using (_stop) await Task.WhenAll(_stop.CancelAsync(), _drained.Task).ConfigureAwait(false);
        }
    }
}
