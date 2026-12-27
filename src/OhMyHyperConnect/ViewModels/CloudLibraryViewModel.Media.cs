using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

internal sealed partial class CloudLibraryViewModel
{
    internal delegate Task<string> SaveMediaFile(string folder, CloudServiceItem item,
        Func<Stream, CancellationToken, Task> download, CancellationToken token);

    internal delegate Task<CloudMediaSaveResult> SaveMediaBackupFile(string folder, CloudServiceItem item,
        CloudLibrary library, CloudMediaBackupOptions options, Func<Stream, CancellationToken, Task> download,
        CancellationToken token);

    internal delegate Task<ICloudMediaBackup> PlanMediaBackupFiles(string folder, CloudLibrary library,
        CloudMediaBackupSettings settings, IReadOnlyList<CloudServiceItem> items, IProgress<int> progress,
        CancellationToken token);

    private readonly Func<CancellationToken, Task<string?>>? _chooseMediaFolder;
    private readonly SaveMediaFile? _saveMediaFile;
    internal SaveMediaBackupFile? SaveMediaBackup { get; init; }
    internal PlanMediaBackupFiles? PlanMediaBackup { private get; init; }
    internal Func<ICloudMediaBackup, CancellationToken, Task<bool>>? ConfirmMediaBackup { private get; init; }
    internal bool CanPreviewMedia => PlanMediaBackup != null && ConfirmMediaBackup != null;

    internal CloudLibraryViewModel(
        Func<CloudLibrary, CloudService, CloudServiceItem, CancellationToken, Task<string?>> openItem,
        Func<CloudLibrary, CloudService, CancellationToken, Task<bool>> verifyDevice,
        Func<CancellationToken, Task<string?>> chooseMediaFolder, SaveMediaFile saveMediaFile)
        : this(openItem, verifyDevice)
    {
        _chooseMediaFolder = chooseMediaFolder;
        _saveMediaFile = saveMediaFile;
    }

    internal sealed record MediaProgress(CloudServiceItem Item, int Completed, int Total, int Failed, long Bytes = 0)
    {
        internal int Skipped { get; init; }
        internal bool Checking { get; init; }
        internal bool Previewing { get; init; }
    }

    internal sealed record MediaSaveResult(string Folder, int Total, IReadOnlyList<string> Paths,
        IReadOnlyList<string> Failures, IReadOnlyList<CloudServiceItem> Remaining, bool Canceled, bool NeedsWebLink)
    {
        internal CloudMediaBackupOptions Options { get; init; }
        internal CloudMediaLayout Layout { get; init; }
        internal IReadOnlyList<string> Skipped { get; init; } = [];
        internal IReadOnlyList<string> TimeWarnings { get; init; } = [];
        internal int Pending => Total - Paths.Count - Skipped.Count - Failures.Count;
    }

    [ObservableProperty]
    internal partial MediaProgress? SavingMedia { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebLink))]
    internal partial MediaSaveResult? MediaResult { get; private set; }

    internal bool CanSelectMedia => (Service is CloudService.Gallery or CloudService.Recordings) &&
        _chooseMediaFolder != null && _saveMediaFile != null;

    internal void SaveMedia(IReadOnlyList<CloudServiceItem> selection) => SaveMedia(selection, default);

    internal void SaveMedia(IReadOnlyList<CloudServiceItem> selection, CloudMediaBackupOptions options) =>
        SaveMedia(selection, options, CloudMediaLayout.Flat, null);

    internal void SaveMedia(IReadOnlyList<CloudServiceItem> selection, CloudMediaBackupOptions options,
        CloudMediaLayout layout, CloudServiceItem? album)
    {
        if (IsBusy || !CanSelectMedia || Library is not { } library || Page is not { } page ||
            !CanPreviewMedia && (layout != CloudMediaLayout.Flat || options != default && SaveMediaBackup == null) ||
            options.Incremental && !library.SupportsMediaAccessCheck ||
            album != null && (Service != CloudService.Gallery || album.Id != _albumId) ||
            selection.Count == 0 || selection.Count > page.Items.Count) return;

        // 只接受当前页或本次查找结果中的原对象。选择器打开期间固定顺序、授权和页面生命周期。
        var available = new HashSet<CloudServiceItem>(page.Items, ReferenceEqualityComparer.Instance);
        var items = selection.ToArray();
        if (!items.All(available.Remove)) return;
        var settings = new CloudMediaBackupSettings(options, layout, layout == CloudMediaLayout.Category ? album : null);
        StartMediaOperation(token => SaveMediaAsync(library, Service, page, items, settings, token));
    }

    private async Task SaveMediaAsync(CloudLibrary library, CloudService service, CloudServicePage page,
        CloudServiceItem[] items, CloudMediaBackupSettings settings, CancellationToken token)
    {
        var view = ViewToken;
        var folder = await _chooseMediaFolder!(token);
        token.ThrowIfCancellationRequested();
        if (folder == null || !ReferenceEquals(Page, page)) return;

        ICloudMediaBackup? plan = null;
        if (CanPreviewMedia)
        {
            try
            {
                plan = await PreviewMediaAsync(folder, library, settings, items, token);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(Page, page) || !await ConfirmMediaBackup!(plan, token)) return;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                if (!view.IsCancellationRequested && ReferenceEquals(Page, page)) Message = "已取消保存预览。";
                return;
            }
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(Page, page)) return;
        }
        MediaResult = null;
        var options = settings.Options;
        var paths = new List<string>();
        var skipped = new List<string>();
        var timeWarnings = new List<string>();
        var failures = new List<string>();
        var remaining = new HashSet<CloudServiceItem>(items, ReferenceEqualityComparer.Instance);
        var restricted = new HashSet<CloudServiceItem>(ReferenceEqualityComparer.Instance);
        var verificationRequested = false;
        var canceled = false;
        var needsWebLink = false;
        foreach (var item in items)
        {
            if (token.IsCancellationRequested) break;
            var completed = paths.Count + skipped.Count + failures.Count;
            SavingMedia = new MediaProgress(item, completed, items.Length, failures.Count)
            {
                Checking = options.Incremental, Skipped = skipped.Count
            };
            try
            {
                if (plan?.Entries[completed] is { Action: CloudMediaPreviewAction.Unavailable } unavailable)
                    throw new CloudFolderException(unavailable.Error ?? "无法保存此原件，请重新预览。");
                CloudMediaSaveResult result;
                try
                {
                    result = await SaveOriginalAsync(library, folder, item, options, plan, token);
                }
                catch (CloudVerificationRequiredException) when (!verificationRequested && CanVerify)
                {
                    // 原临时文件已经清理。仅继续触发验证的这一项，其他条目仍逐一复核权限。
                    token.ThrowIfCancellationRequested();
                    verificationRequested = true;
                    if (!await _verifyDevice!(library, service, token))
                    {
                        canceled = true;
                        break;
                    }
                    token.ThrowIfCancellationRequested();
                    result = await SaveOriginalAsync(library, folder, item, options, plan, token);
                }
                // 返回时已完成原件提交或同一文件的双重核对，即使此刻取消也保留该项结果。
                if (result.Skipped) skipped.Add(result.Path);
                else paths.Add(result.Path);
                if (result.TimeWarning != null) timeWarnings.Add($"{result.Path} · {result.TimeWarning}");
                remaining.Remove(item);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                var denied = IsRestricted(error);
                if (denied)
                {
                    restricted.Add(item);
                    remaining.Remove(item);
                }
                var label = denied ? $"第 {completed + 1} 项" : item.Name;
                var reason = error switch
                {
                    CloudMediaDestinationException => error.Message,
                    CloudGallerySearchException => "相册请求过于频繁，已停止本批保存，请稍后重试。",
                    _ => FailureMessage(error, service)
                };
                failures.Add($"{label} · {reason}");
                needsWebLink |= error is CloudItemAccessException or CloudEncryptionException or
                    CloudVerificationRequiredException or CloudContentIntegrityException or CloudRecordingException;
                if (ShouldStopMediaSave(error)) break;
            }
        }

        // 用户取消时保留本次结果。切换服务、账号或关闭窗口后不向新页面回写。
        if (view.IsCancellationRequested || !ReferenceEquals(Page, page)) return;
        if (restricted.Count > 0)
        {
            SetPageAfterRemoval(page with
            {
                Items = page.Items.Where(item => !restricted.Contains(item)).ToArray(),
                ProtectedCount = page.ProtectedCount + restricted.Count
            });
        }
        SavingMedia = null;
        MediaResult = new MediaSaveResult(folder, items.Length, paths, failures, items.Where(remaining.Contains).ToArray(),
            canceled || token.IsCancellationRequested && paths.Count + skipped.Count + failures.Count < items.Length,
            needsWebLink)
        {
            Options = options, Layout = settings.Layout, Skipped = skipped, TimeWarnings = timeWarnings
        };
    }

    private async Task<ICloudMediaBackup> PreviewMediaAsync(string folder, CloudLibrary library,
        CloudMediaBackupSettings settings, CloudServiceItem[] items, CancellationToken token)
    {
        SavingMedia = new MediaProgress(items[0], 0, items.Length, 0) { Previewing = true };
        var progress = new Progress<int>(index =>
        {
            if (!token.IsCancellationRequested && _request?.Token == token &&
                SavingMedia is { Previewing: true } current && index > current.Completed && index < items.Length)
                SavingMedia = current with { Item = items[index], Completed = index };
        });
        try
        {
            return await Task.Run(() => PlanMediaBackup!(folder, library, settings, items, progress, token), token);
        }
        catch (CloudMediaDestinationException error)
        {
            throw new CloudFolderException(error.Message);
        }
        finally
        {
            if (_request?.Token == token) SavingMedia = null;
        }
    }

    private static bool ShouldStopMediaSave(Exception error) => error switch
    {
        CloudLoginRequiredException or CloudEncryptionException { IsRoot: true } or CloudGallerySearchException => true,
        HttpRequestException { StatusCode: null or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
            => true,
        // 单项的名称、权限或内容错误不影响同页其他原件。目录或磁盘不可写时停止本批。
        CloudFolderException or PathTooLongException or InvalidDataException or CloudItemAccessException => false,
        UnauthorizedAccessException or IOException => true,
        _ => false
    };

    private async Task<CloudMediaSaveResult> SaveOriginalAsync(CloudLibrary library, string folder, CloudServiceItem item,
        CloudMediaBackupOptions options, ICloudMediaBackup? plan, CancellationToken token)
    {
        // 预览只读本机。确认后的每项下载、跳过复核及设备验证后重试共用请求间隔。
        if (plan != null || PageSearch != null) await WaitForLibraryRequestAsync(token);
        IProgress<long> progress = new Progress<long>(bytes =>
        {
            if (!token.IsCancellationRequested && _request?.Token == token &&
                SavingMedia is { } current && ReferenceEquals(current.Item, item))
                SavingMedia = current with { Bytes = bytes, Checking = false };
        });
        return await Task.Run(async () =>
        {
            if (plan != null) return await plan.SaveAsync(item, DownloadAsync, token).ConfigureAwait(false);
            if (options != default)
                return await SaveMediaBackup!(folder, item, library, options, DownloadAsync, token).ConfigureAwait(false);
            var path = await _saveMediaFile!(folder, item, DownloadAsync, token).ConfigureAwait(false);
            return new CloudMediaSaveResult(path);
        }, token);

        async Task DownloadAsync(Stream output, CancellationToken ct)
        {
            if (options.Incremental) progress.Report(0);
            using var destination = new MediaProgressStream(output, progress);
            await library.DownloadAsync(item, destination, ct).ConfigureAwait(false);
        }
    }

    // 只统计写入临时文件的字节。输出流的所有权、长度校验和提交仍由原件保存器负责。
    private sealed class MediaProgressStream(Stream output, IProgress<long> progress) : Stream
    {
        private long _written;
        private long _lastReport;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => output.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken token) => output.FlushAsync(token);

        public override void Write(byte[] buffer, int offset, int count)
        {
            output.Write(buffer, offset, count);
            Report(count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await output.WriteAsync(buffer, token).ConfigureAwait(false);
            Report(buffer.Length);
        }

        private void Report(int count)
        {
            _written += count;
            var now = Environment.TickCount64;
            if (now - _lastReport < 150) return;
            _lastReport = now;
            progress.Report(_written);
        }
    }
}
