using System.Runtime.CompilerServices;

namespace OhMyHyperConnect.Core.Cloud;

/// <summary>一次云服务登录下的只读内容。退出或切换账号时先停止所有读取，再释放授权。</summary>
public sealed partial class CloudLibrary
{
    private sealed record Origin(CloudService Service);

    private readonly CloudBridge _bridge;
    private readonly ICloudServices _services;
    private readonly Action _expired;
    private readonly ConditionalWeakTable<CloudServiceItem, Origin> _items = new();
    private readonly SemaphoreSlim _thumbnails = new(4);
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _active;
    private bool _stopping;

    internal CloudLibrary(CloudBridge bridge, ICloudServices services, CancellationToken expired, Action reportExpiration)
    {
        _bridge = bridge;
        _services = services;
        _expired = reportExpiration;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(expired);
        Lifetime = _lifetime.Token;
        if (_services is ICloudDeviceVerification provider) provider.VerificationChanged += OnVerificationChanged;
    }

    public CancellationToken Lifetime { get; }
    public event Action? VerificationChanged;

    private void OnVerificationChanged()
    {
        if (!Lifetime.IsCancellationRequested) VerificationChanged?.Invoke();
    }

    public bool SupportsVerification(CloudService service) =>
        !Lifetime.IsCancellationRequested && _services is ICloudDeviceVerification provider &&
        provider.SupportsVerification(service);

    public long GetVerificationVersion(CloudService service) =>
        SupportsVerification(service) ? Verification(service).GetVerificationVersion(service) : 0;

    public bool RequiresGalleryPreviewVerification(CloudServiceItem item) =>
        !Lifetime.IsCancellationRequested && _items.TryGetValue(item, out var origin) &&
        origin.Service is CloudService.Gallery or CloudService.Albums &&
        _services is ICloudDeviceVerification provider && provider.RequiresGalleryPreviewVerification(item);

    public Task RequestVerificationCodeAsync(CloudService service, CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            await Verification(service).RequestVerificationCodeAsync(service, token).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public Task VerifyDeviceAsync(CloudService service, ReadOnlyMemory<char> code, CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            await Verification(service).VerifyDeviceAsync(service, code, token).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    private ICloudDeviceVerification Verification(CloudService service) =>
        _services is ICloudDeviceVerification provider && provider.SupportsVerification(service)
            ? provider : throw new CloudEncryptionException();

    public Task<CloudServicePage> ListAsync(CloudService service, string? albumId, string? page,
        CancellationToken cancellationToken) => RunAsync(async token =>
    {
        var result = await (service switch
        {
            CloudService.Gallery => _services.ListGalleryAsync(false, albumId, page, token),
            CloudService.Albums => _services.ListGalleryAsync(true, null, page, token),
            CloudService.Recordings => _services.ListRecordingsAsync(page, token),
            CloudService.Notes => _services.ListNotesAsync(page, token),
            CloudService.Todos when page == null && _services is ICloudTodos todos => todos.ListTodosAsync(token),
            _ => throw new ArgumentOutOfRangeException(nameof(service))
        }).ConfigureAwait(false);

        if (result.NextPage != null && (result.NextPage == page || string.IsNullOrWhiteSpace(result.NextPage)))
            throw new InvalidDataException("云服务分页未继续，请刷新后重试。");
        var origin = new Origin(service);
        foreach (var item in result.Items)
        {
            // 依据原对象而非可跨服务、跨账号重复的 ID 识别来源，翻页后允许回收旧条目。
            if (_items.GetValue(item, _ => origin).Service != service) throw new InvalidDataException();
        }
        return service == CloudService.Notes ? ReviewNotes(result) : result;
    }, cancellationToken);

    public Task<byte[]?> GetThumbnailAsync(CloudServiceItem item, bool large, CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            if (ServiceOf(item) is not (CloudService.Gallery or CloudService.Albums))
                throw new CloudItemAccessException();
            if (large) return await _services.GetThumbnailAsync(item, true, token).ConfigureAwait(false);
            await _thumbnails.WaitAsync(token).ConfigureAwait(false);
            try { return await _services.GetThumbnailAsync(item, false, token).ConfigureAwait(false); }
            finally { _thumbnails.Release(); }
        }, cancellationToken);

    public Task<string> ReadNoteAsync(CloudServiceItem item, CancellationToken cancellationToken) =>
        RunAsync(token => ServiceOf(item) == CloudService.Notes
            ? _services.ReadNoteAsync(item, token)
            : throw new CloudItemAccessException(), cancellationToken);

    public Task<string> ReadNoteMarkdownAsync(CloudServiceItem item, CancellationToken cancellationToken) =>
        RunAsync(token => ServiceOf(item) == CloudService.Notes && _services is ICloudNoteExport export
            ? export.ReadNoteMarkdownAsync(item, token)
            : throw new CloudItemAccessException(), cancellationToken);

    public Task DownloadAsync(CloudServiceItem item, Stream destination, CancellationToken cancellationToken) =>
        RunAsync(async token =>
        {
            var download = ServiceOf(item) switch
            {
                CloudService.Gallery => _services.DownloadGalleryAsync(item, destination, token),
                CloudService.Recordings => _services.DownloadRecordingAsync(item, destination, token),
                _ => throw new CloudItemAccessException()
            };
            await download.ConfigureAwait(false);
            return true;
        }, cancellationToken);

    private CloudService ServiceOf(CloudServiceItem item) =>
        _items.TryGetValue(item, out var origin) ? origin.Service : throw new CloudItemAccessException();

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
        var catalog = _bridge.CatalogSnapshot;
        lock (_gate)
        {
            if (_stopping) throw new OperationCanceledException();
            request.Token.ThrowIfCancellationRequested();
            _active++;
        }
        try
        {
            var result = await read(request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (CloudEncryptionException error) when (error.IsRoot && !error.IsUnconfirmed)
        {
            // 服务返回拒绝时，适配器会复核云盘根目录。只有明确的根目录结果能暂停按需下载。
            request.Token.ThrowIfCancellationRequested();
            _bridge.ReportRootProtection(catalog);
            throw;
        }
        catch (CloudLoginRequiredException)
        {
            if (!request.IsCancellationRequested) _expired();
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (--_active == 0 && _stopping) _drained.TrySetResult();
            }
        }
    }

    internal async Task StopAsync()
    {
        if (_services is ICloudDeviceVerification provider) provider.VerificationChanged -= OnVerificationChanged;
        lock (_gate)
        {
            _stopping = true;
            if (_active == 0) _drained.TrySetResult();
        }
        using (_lifetime)
        using (_thumbnails)
            await Task.WhenAll(_lifetime.CancelAsync(), _drained.Task).ConfigureAwait(false);
    }
}
