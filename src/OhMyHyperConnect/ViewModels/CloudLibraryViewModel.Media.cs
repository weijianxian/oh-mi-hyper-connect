using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

internal sealed partial class CloudLibraryViewModel
{
    internal delegate Task<string> SaveMediaFile(string folder, CloudServiceItem item,
        Func<Stream, CancellationToken, Task> download, CancellationToken token);

    private readonly Func<CancellationToken, Task<string?>>? _chooseMediaFolder;
    private readonly SaveMediaFile? _saveMediaFile;

    internal CloudLibraryViewModel(
        Func<CloudLibrary, CloudService, CloudServiceItem, CancellationToken, Task<string?>> openItem,
        Func<CloudLibrary, CloudService, CancellationToken, Task<bool>> verifyDevice,
        Func<CancellationToken, Task<string?>> chooseMediaFolder, SaveMediaFile saveMediaFile)
        : this(openItem, verifyDevice)
    {
        _chooseMediaFolder = chooseMediaFolder;
        _saveMediaFile = saveMediaFile;
    }

    internal sealed record MediaProgress(CloudServiceItem Item, int Completed, int Total, int Failed, long Bytes = 0);
    internal sealed record MediaSaveResult(string Folder, int Total, IReadOnlyList<string> Paths,
        IReadOnlyList<string> Failures, IReadOnlyList<CloudServiceItem> Remaining, bool Canceled, bool NeedsWebLink);

    [ObservableProperty]
    internal partial MediaProgress? SavingMedia { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebLink))]
    internal partial MediaSaveResult? MediaResult { get; private set; }

    internal bool CanSelectMedia => (Service is CloudService.Gallery or CloudService.Recordings) &&
        _chooseMediaFolder != null && _saveMediaFile != null;

    internal void SaveMedia(IReadOnlyList<CloudServiceItem> selection)
    {
        if (IsBusy || !CanSelectMedia || Library is not { } library || Page is not { } page ||
            selection.Count == 0 || selection.Count > page.Items.Count) return;

        // 只接受当前页或本次查找结果中的原对象。选择器打开期间固定顺序、授权和页面生命周期。
        var available = new HashSet<CloudServiceItem>(page.Items, ReferenceEqualityComparer.Instance);
        var items = selection.ToArray();
        if (!items.All(available.Remove)) return;
        Start(token => SaveMediaAsync(library, Service, page, items, token));
    }

    private async Task SaveMediaAsync(CloudLibrary library, CloudService service, CloudServicePage page,
        CloudServiceItem[] items, CancellationToken token)
    {
        var view = ViewToken;
        var folder = await _chooseMediaFolder!(token);
        token.ThrowIfCancellationRequested();
        if (folder == null) return;

        MediaResult = null;
        var paths = new List<string>();
        var failures = new List<string>();
        var remaining = new HashSet<CloudServiceItem>(items, ReferenceEqualityComparer.Instance);
        var restricted = new HashSet<CloudServiceItem>(ReferenceEqualityComparer.Instance);
        var verificationRequested = false;
        var canceled = false;
        var needsWebLink = false;
        foreach (var item in items)
        {
            if (token.IsCancellationRequested) break;
            var completed = paths.Count + failures.Count;
            SavingMedia = new MediaProgress(item, completed, items.Length, failures.Count);
            try
            {
                string path;
                try
                {
                    path = await SaveOriginalAsync(library, folder, item, token);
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
                    path = await SaveOriginalAsync(library, folder, item, token);
                }
                // 无覆盖移动完成才算成功。即使此刻点了取消，也要记下已提交的文件。
                paths.Add(path);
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
                failures.Add($"{label} · {FailureMessage(error, service)}");
                needsWebLink |= error is CloudItemAccessException or CloudEncryptionException or
                    CloudVerificationRequiredException or CloudContentIntegrityException or CloudRecordingException;
                if (ShouldStopMediaSave(error)) break;
            }
        }

        // 用户取消时保留本次结果。切换服务、账号或关闭窗口后不向新页面回写。
        if (view.IsCancellationRequested || !ReferenceEquals(Page, page)) return;
        if (restricted.Count > 0)
        {
            Page = page with
            {
                Items = page.Items.Where(item => !restricted.Contains(item)).ToArray(),
                ProtectedCount = page.ProtectedCount + restricted.Count
            };
        }
        SavingMedia = null;
        MediaResult = new MediaSaveResult(folder, items.Length, paths, failures, items.Where(remaining.Contains).ToArray(),
            canceled || token.IsCancellationRequested && paths.Count + failures.Count < items.Length, needsWebLink);
    }

    private static bool ShouldStopMediaSave(Exception error) => error switch
    {
        CloudLoginRequiredException or CloudEncryptionException { IsRoot: true } => true,
        HttpRequestException { StatusCode: null or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
            => true,
        // 单项的名称、权限或内容错误不影响同页其他原件。目录或磁盘不可写时停止本批。
        CloudFolderException or PathTooLongException or InvalidDataException or CloudItemAccessException => false,
        UnauthorizedAccessException or IOException => true,
        _ => false
    };

    private async Task<string> SaveOriginalAsync(CloudLibrary library, string folder, CloudServiceItem item,
        CancellationToken token)
    {
        if (PageSearch != null) await WaitForLibraryRequestAsync(token);
        var progress = new Progress<long>(bytes =>
        {
            if (!token.IsCancellationRequested && _request?.Token == token &&
                SavingMedia is { } current && ReferenceEquals(current.Item, item))
                SavingMedia = current with { Bytes = bytes };
        });
        return await Task.Run(() => _saveMediaFile!(folder, item, async (output, ct) =>
        {
            using var destination = new MediaProgressStream(output, progress);
            await library.DownloadAsync(item, destination, ct).ConfigureAwait(false);
        }, token), token);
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
