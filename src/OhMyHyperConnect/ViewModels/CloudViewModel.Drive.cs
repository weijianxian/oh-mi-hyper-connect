using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class CloudViewModel
{
    private Task _quotaWork = Task.CompletedTask;
    private Task _fileWork = Task.CompletedTask;
    private CancellationTokenSource? _quotaRequest;
    private CancellationTokenSource? _fileRequest;
    private bool _driveSelected;

    [ObservableProperty]
    public partial bool ShowQuota { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReadQuota))]
    public partial bool ReadingQuota { get; private set; }

    [ObservableProperty]
    public partial string? QuotaText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuota), nameof(QuotaPercent))]
    internal partial CloudQuota? Quota { get; private set; }

    public bool CanReadQuota => IsIdle && !ReadingQuota;
    public bool HasQuota => Quota is { TotalBytes: > 0 };
    public double QuotaPercent => Quota is { TotalBytes: > 0 } quota
        ? Math.Clamp(100d * quota.UsedBytes / quota.TotalBytes, 0, 100) : 0;

    [ObservableProperty]
    public partial bool ShowFiles { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveFile))]
    public partial bool ReadingFiles { get; private set; }

    [ObservableProperty]
    public partial string? FileMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoUp))]
    internal partial CloudFileListing? Listing { get; private set; }

    public bool CanGoUp => IsIdle && Listing is { Folder: not null } or { Query.Length: > 0 };

    internal void SelectDrive(bool selected)
    {
        if (_driveSelected == selected) return;
        _driveSelected = selected;
        UpdateDrive();
    }

    private void PauseDrive(CloudOperation operation)
    {
        // 前台连接和刷新优先，容量读取不能占住网桥的操作队列。
        if (ReadingQuota || operation is CloudOperation.SignIn or CloudOperation.Restore or CloudOperation.Refresh)
            ClearQuota();
        if (operation is not (CloudOperation.Open or CloudOperation.SaveFile)) ClearFiles();
    }

    private void UpdateDrive(bool accessChanged = false, CloudFileListing? resume = null)
    {
        var active = _driveSelected && !_closed && !_lifetime.IsCancellationRequested &&
                     IsSignedIn && !Status.IsRootProtected;
        ShowQuota = active && _bridge.SupportsQuota && (IsIdle || QuotaText != null);
        if (!ShowQuota) ClearQuota();
        else if (CanReadQuota && QuotaText == null) RefreshQuota();

        var previous = Listing ?? resume;
        var available = active && IsConnected && _bridge.HasSnapshot;
        if (!available || accessChanged) ClearFiles(clearSave: !available);
        if (!available || !IsIdle) return;
        ShowFiles = true;
        if (Listing == null && !ReadingFiles)
            Browse(previous?.Folder, query: previous?.Query ?? "");
    }

    private void ClearQuota()
    {
        _quotaRequest?.Cancel();
        _quotaRequest = null;
        ShowQuota = false;
        ReadingQuota = false;
        Quota = null;
        QuotaText = null;
    }

    internal void CancelQuota() => _quotaRequest?.Cancel();

    internal void RefreshQuota()
    {
        if (!ShowQuota || !CanReadQuota) return;
        _quotaWork = ReadQuotaAsync(_quotaWork);
    }

    private async Task ReadQuotaAsync(Task previous)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _quotaRequest = request;
        ReadingQuota = true;
        Quota = null;
        QuotaText = "正在读取云空间…";
        try
        {
            await previous;
            request.Token.ThrowIfCancellationRequested();
            var quota = await _bridge.GetQuotaAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            Quota = quota;
            var usage = $"已用 {FileItem.FormatSize(quota.UsedBytes)} / {FileItem.FormatSize(quota.TotalBytes)}";
            var remaining = quota.UsedBytes > quota.TotalBytes
                ? $"超出 {FileItem.FormatSize(quota.UsedBytes - quota.TotalBytes)}"
                : $"剩余 {FileItem.FormatSize(quota.FreeBytes)}";
            var drive = quota.DriveBytes is long bytes ? $" · 云盘占用 {FileItem.FormatSize(bytes)}" : "";
            QuotaText = $"{usage} · {remaining}{drive}";
        }
        catch (Exception error)
        {
            if (_closed || _lifetime.IsCancellationRequested) return;
            // 切页取消时，网桥可能已确认授权失效并完成签退。只采用当前状态。
            var current = _bridge.Status;
            if (IsIdle && IsSignedIn && !current.IsSignedIn)
            {
                Status = current;
                RequireSignIn();
                UpdateDrive();
                return;
            }
            if (_quotaRequest != request) return;
            QuotaText = error switch
            {
                _ when request.IsCancellationRequested => "已取消读取云空间。",
                CloudItemAccessException or CloudEncryptionException => "暂时无权查看云空间用量。",
                TimeoutException or OperationCanceledException => "读取云空间超时，请刷新重试。",
                _ => "暂时无法读取云空间，请刷新重试。"
            };
        }
        finally
        {
            if (_quotaRequest == request)
            {
                _quotaRequest = null;
                ReadingQuota = false;
            }
        }
    }

    private void ClearFiles(bool clearSave = true)
    {
        if (Operation == CloudOperation.SaveFile) _current?.Cancel();
        if (clearSave)
        {
            SavedFilePath = null;
            FileSaveMessage = null;
        }
        _fileRequest?.Cancel();
        _fileRequest = null;
        ReadingFiles = false;
        ShowFiles = false;
        Listing = null;
        FileMessage = null;
    }

    internal void Search(string query) => Browse(Listing?.Folder, query: query.Trim());

    internal void GoUp()
    {
        if (Listing is { } listing && _bridge.IsCurrent(listing))
            Browse(listing.Folder, locate: listing.Query.Length == 0);
    }

    internal void BrowseRoot() => Browse(null);

    internal bool IsCurrent(CloudFileListing listing) =>
        ShowFiles && ReferenceEquals(listing, Listing) && _bridge.IsCurrent(listing);

    internal void Activate(CloudFileListing listing, CloudEntry entry)
    {
        if (!IsCurrent(listing)) return;
        if (entry.Item.IsFolder) Browse(entry);
        else if (listing.Query.Length > 0) Browse(entry, locate: true);
    }

    private void Browse(CloudEntry? target, bool locate = false, string query = "")
    {
        if (!ShowFiles || !IsIdle) return;
        _fileRequest?.Cancel();
        // 旧请求可能还在排序。连续查找时只允许一份结果集在后台构建。
        _fileWork = ReadFilesAsync(_fileWork, target, locate, query);
    }

    private async Task ReadFilesAsync(Task previous, CloudEntry? target, bool locate, string query)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _fileRequest = request;
        ReadingFiles = true;
        FileMessage = query.Length == 0 ? "正在读取目录…" : "正在查找…";
        try
        {
            var token = request.Token;
            await previous;
            token.ThrowIfCancellationRequested();
            var listing = await Task.Run(() => _bridge.BrowseFiles(target, locate, query, token), token);
            token.ThrowIfCancellationRequested();
            if (!_bridge.IsCurrent(listing)) throw new CloudItemAccessException();
            Listing = listing;
            var count = listing.Entries.Count;
            FileMessage = (query.Length, count) switch
            {
                (0, 0) => "此目录没有可显示的项目",
                (0, _) => $"共 {count:N0} 项",
                (_, 0) => "没有找到匹配项",
                _ => $"找到 {count:N0} 项"
            };
        }
        catch (Exception) when (request.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            Listing = null;
            FileMessage = "无法读取当前目录，请刷新云盘后重试。";
        }
        finally
        {
            if (_fileRequest == request)
            {
                _fileRequest = null;
                ReadingFiles = false;
            }
        }
    }
}
