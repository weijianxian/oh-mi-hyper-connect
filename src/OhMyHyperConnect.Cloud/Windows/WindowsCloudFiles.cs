using System.Runtime.InteropServices;
using System.Security.Principal;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed class WindowsCloudFiles : ICloudFiles
{
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly string _stateDirectory;
    private CloudFilesRoot? _root;
    private CloudFilesCallbacks? _callbacks;
    private bool _disposed;

    public WindowsCloudFiles() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "OhMyHyperConnect", "Cloud"))
    {
    }

    internal WindowsCloudFiles(string stateDirectory) => _stateDirectory = stateDirectory;

    public Task ConnectAsync(string rootPath, string accountId,
        Func<CloudItem, Stream, CancellationToken, Task> download, CancellationToken cancellationToken) =>
        RunAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(download);
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ||
                RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new CloudFolderException("云盘需要 Windows 10 2004 或更新版本及 x64 进程。");

            var path = CloudFilesSnapshot.NormalizeRoot(rootPath);
            using var user = WindowsIdentity.GetCurrent();
            var sid = user.User?.Value ?? throw new IOException("无法确认当前 Windows 用户。");
            var identity = CloudFilesSnapshot.RootIdentity(path, accountId, sid);
            if (_callbacks != null)
                throw new InvalidOperationException("请先断开当前云盘目录。");

            var root = new CloudFilesRoot(path, identity, _stateDirectory, sid);
            var callbacks = new CloudFilesCallbacks(identity, download);
            if (_root?.Matches(identity) != true) _root = null;
            _root?.Registration.Retain();
            try
            {
                await root.ConnectAsync(callbacks, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await callbacks.Transfers.StopAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                // 即使目录预检或连接失败，也保留已核验的旧根，供显式断开重试。
                if (root.Registration.Owned) _root = root;
            }
            _callbacks = callbacks;
        }, cancellationToken);

    public Task ApplyAsync(CloudSnapshot snapshot, CancellationToken cancellationToken) =>
        RunAsync(() =>
        {
            if (_callbacks == null || _root == null)
                throw new InvalidOperationException("请先连接云盘目录。");
            return _root.ApplyAsync(snapshot, _callbacks, cancellationToken);
        }, cancellationToken);

    public Task OpenFolderAsync(CancellationToken cancellationToken) =>
        RunAsync(() =>
        {
            if (_callbacks == null || _root == null)
                throw new InvalidOperationException("请先连接云盘目录。");
            return _root.OpenFolderAsync(cancellationToken);
        }, cancellationToken);

    public Task DisconnectAsync(bool unregister, CancellationToken cancellationToken) =>
        RunAsync(() => DisconnectCoreAsync(unregister), cancellationToken);

    public Task RollbackAsync(CancellationToken cancellationToken) =>
        RunAsync(() => DisconnectCoreAsync(unregister: true, rollback: true), cancellationToken);

    private async Task DisconnectCoreAsync(bool unregister, bool rollback = false)
    {
        if (_callbacks != null)
        {
            await _callbacks.DisconnectAsync().ConfigureAwait(false);
            _callbacks = null;
        }
        if (_root == null) return;
        if (!unregister)
            _root.Registration.Retain();
        else
        {
            await _root.Registration.ReleaseAsync(rollback, _root.UnregisterAsync).ConfigureAwait(false);
            if (!_root.Registration.Owned) _root = null;
        }
    }

    private async Task RunAsync(Func<Task> operation, CancellationToken token, bool disposing = false)
    {
        await _operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_disposed && disposing) return;
            ObjectDisposedException.ThrowIf(_disposed, this);
            // 同步的 CFAPI 和目录遍历始终在工作线程执行。退出时等待已提交的清理完成。
            await Task.Run(operation, token).ConfigureAwait(false);
            if (disposing) _disposed = true;
        }
        finally
        {
            _operations.Release();
        }
    }

    public ValueTask DisposeAsync() =>
        new(RunAsync(() => DisconnectCoreAsync(false), CancellationToken.None, disposing: true));
}

// 只在成功撤销后清除归属。失败时允许相同的回滚或显式断开重试。
internal sealed class CloudFilesRegistration
{
    internal bool Owned { get; private set; }
    private bool _created;

    internal void Attach(bool created)
    {
        Owned = true;
        _created = created;
    }

    internal void Retain() => _created = false;

    internal async Task ReleaseAsync(bool rollback, Func<Task> unregister)
    {
        if (!Owned || (rollback && !_created)) return;
        await unregister().ConfigureAwait(false);
        Owned = false;
        _created = false;
    }
}
