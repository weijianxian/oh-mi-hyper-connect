using System.Buffers;
using System.Security.Cryptography;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

internal enum CloudFileStatus : uint
{
    Success = 0,
    NotInSync = 0xC000CF08,
    InvalidRequest = 0xC000CF0B,
    ValidationFailed = 0xC000CF0E,
    AuthenticationFailed = 0xC000CF0F,
    InsufficientResources = 0xC000CF10,
    NetworkUnavailable = 0xC000CF11,
    Unsuccessful = 0xC000CF12,
    AccessDenied = 0xC000CF18,
    Cancelled = 0xC000CF1B,
    Timeout = 0xC000CF1F
}

internal readonly record struct CloudRequest(long Connection, long Transfer, long Request);

internal readonly record struct CloudRange(long Start, long End)
{
    internal static CloudRange Required(long offset, long length, long size)
    {
        if (offset < 0 || offset >= size || length is 0 or < -1)
            throw new ArgumentOutOfRangeException(nameof(offset));

        const long page = 4096;
        var end = length == -1 || length >= size - offset ? size : offset + length;
        var padding = (page - end % page) % page;
        return new CloudRange(offset - offset % page, end + Math.Min(padding, size - end));
    }
}

internal interface ICloudTransferSink
{
    void Report(CloudRequest request, long total, long completed);
    void Execute(CloudRequest request, CloudRange range, CloudFileStatus status, ReadOnlySpan<byte> data);
}

internal sealed class CloudFilesTransfers(
    Func<CloudItem, Stream, CancellationToken, Task> download, ICloudTransferSink sink)
{
    internal const int BlockSize = 256 * 1024;
    private const int MaxPending = 64;
    private readonly SemaphoreSlim _slots = new(3);
    private readonly Lock _gate = new();
    private readonly List<Pending> _pending = [];
    private Dictionary<long, CloudFilesSnapshot.Entry> _files = [];
    private bool _paused;
    private bool _stopping;

    private sealed class Pending(CloudRequest request, CloudRange range, CloudItem item)
    {
        public CloudRequest Request { get; } = request;
        public CloudRange Range { get; } = range;
        public CloudItem Item { get; } = item;
        public CancellationTokenSource Stop { get; } = new();
        public Task Worker { get; set; } = Task.CompletedTask;
        public Task Cancellation { get; private set; } = Task.CompletedTask;
        public CloudFileStatus CancelStatus { get; private set; } = CloudFileStatus.Cancelled;
        public bool Finished { get; set; }
        private List<CloudRange>? _remaining;

        public void CancelRange(CloudRange cancelled, bool timedOut)
        {
            if (Finished || Stop.IsCancellationRequested || cancelled.Start >= Range.End || cancelled.End <= Range.Start)
                return;
            if (cancelled.Start <= Range.Start && cancelled.End >= Range.End)
            {
                Cancel(timedOut);
                return;
            }
            _remaining ??= [Range];
            for (var index = _remaining.Count - 1; index >= 0; index--)
            {
                var part = _remaining[index];
                if (part.End <= cancelled.Start || part.Start >= cancelled.End) continue;
                _remaining.RemoveAt(index);
                if (part.Start < cancelled.Start) _remaining.Add(new(part.Start, cancelled.Start));
                if (part.End > cancelled.End) _remaining.Add(new(cancelled.End, part.End));
            }
            if (_remaining.Count == 0) Cancel(timedOut);
        }

        public void Cancel(bool timedOut)
        {
            if (Finished || Stop.IsCancellationRequested) return;
            if (timedOut) CancelStatus = CloudFileStatus.Timeout;
            Cancellation = Stop.CancelAsync();
        }
    }

    internal void Publish(Dictionary<long, CloudFilesSnapshot.Entry> files)
    {
        lock (_gate)
        {
            _files = files;
            _paused = false;
        }
    }

    internal async Task RefreshAsync(byte[] rootIdentity, CloudSnapshot source,
        Func<CloudFilesSnapshot, Dictionary<long, CloudFilesSnapshot.Entry>> apply, CancellationToken token)
    {
        // 部分快照可能撤销旧文件的读取权限，先停止下载。准备失败时没有可恢复的授权。
        CloudFilesSnapshot Prepare() => new(rootIdentity, source, token);
        var snapshot = source.ProtectedCount > 0 ? null : Prepare();
        await DrainAsync(stopping: false).ConfigureAwait(false);
        try
        {
            snapshot ??= Prepare();
            Publish(apply(snapshot));
        }
        catch
        {
            // 只恢复两次快照都认可的旧版本。局部更新、移除和替换的文件在下次成功 Apply 前拒绝读取。
            lock (_gate)
            {
                foreach (var (id, old) in _files)
                    if (snapshot == null || !snapshot.ByPath.TryGetValue(old.Path, out var current) ||
                        !current.Identity.AsSpan().SequenceEqual(old.Identity))
                        _files.Remove(id);
                _paused = false;
            }
            throw;
        }
    }

    internal void Fetch(CloudRequest request, long fileId, long size, ReadOnlySpan<byte> identity, CloudRange range)
    {
        CloudFileStatus failure;
        lock (_gate)
        {
            if (_stopping)
                failure = CloudFileStatus.Cancelled;
            else if (_paused || !_files.TryGetValue(fileId, out var entry) || entry.Item.IsFolder || entry.Item.Size != size ||
                     !identity.SequenceEqual(entry.Identity))
                failure = CloudFileStatus.NotInSync;
            else if (_pending.Count >= MaxPending)
                failure = CloudFileStatus.InsufficientResources;
            else
            {
                var job = new Pending(request, range, entry.Item);
                _pending.Add(job);
                job.Worker = Task.Run(() => RunAsync(job));
                return;
            }
        }
        Fail(request, range, failure);
    }

    internal void Cancel(CloudRequest request, CloudRange range, bool timedOut)
    {
        lock (_gate)
        {
            // 一个 TransferKey 可有多次请求。子区间取消后其余字节仍需要，CFAPI 允许多交付。
            foreach (var job in _pending)
                if (job.Request == request)
                    job.CancelRange(range, timedOut);
        }
    }

    internal Task StopAsync() => DrainAsync(stopping: true);

    private async Task DrainAsync(bool stopping)
    {
        Task[] workers;
        lock (_gate)
        {
            _stopping |= stopping;
            _paused = true;
            if (stopping) _files = [];
            foreach (var job in _pending) job.Cancel(false);
            workers = _pending.Select(job => job.Worker).ToArray();
        }
        await Task.WhenAll(workers).ConfigureAwait(false);
        if (stopping) _slots.Dispose();
    }

    private async Task RunAsync(Pending job)
    {
        var token = job.Stop.Token;
        var offset = job.Range.Start;
        try
        {
            await using (var progress = new Timer(_ => TryReport(job, 0), null, TimeSpan.Zero, TimeSpan.FromSeconds(10)))
                await _slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var temporary = Path.Join(Path.GetTempPath(), $"omhc-{Guid.NewGuid():N}.tmp");
                await using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);
                await StageAsync(job, file, token).ConfigureAwait(false);
                TryReport(job, job.Item.Size);

                file.Position = offset;
                var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
                try
                {
                    while (offset < job.Range.End)
                    {
                        var length = (int)Math.Min(BlockSize, job.Range.End - offset);
                        await file.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        sink.Execute(job.Request, new CloudRange(offset, offset + length),
                            CloudFileStatus.Success, buffer.AsSpan(0, length));
                        offset += length;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (Exception error)
        {
            var status = token.IsCancellationRequested ? job.CancelStatus : error switch
            {
                CloudLoginRequiredException => CloudFileStatus.AuthenticationFailed,
                CloudEncryptionException { IsUnconfirmed: true } => CloudFileStatus.Unsuccessful,
                CloudEncryptionException or CloudItemAccessException => CloudFileStatus.AccessDenied,
                InvalidDataException or EndOfStreamException => CloudFileStatus.ValidationFailed,
                OperationCanceledException => CloudFileStatus.Cancelled,
                TimeoutException => CloudFileStatus.Timeout,
                HttpRequestException => CloudFileStatus.NetworkUnavailable,
                _ => CloudFileStatus.Unsuccessful
            };
            if (offset < job.Range.End)
                Fail(job.Request, new CloudRange(offset, job.Range.End), status);
        }
        finally
        {
            lock (_gate) job.Finished = true;
            await job.Cancellation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            job.Stop.Dispose();
            lock (_gate) _pending.Remove(job);
        }
    }

    private async Task StageAsync(Pending job, FileStream file, CancellationToken token)
    {
        var item = job.Item;
        var handle = file.SafeFileHandle;
        // 下载和复核期间尚无 TRANSFER_DATA。定时报告进度，避免 Windows 的 60 秒超时。
        await using var timer = new Timer(_ =>
        {
            try { TryReport(job, Math.Min(RandomAccess.GetLength(handle), item.Size - 1)); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }, null, TimeSpan.Zero, TimeSpan.FromSeconds(5));

        token.ThrowIfCancellationRequested();
        await download(item, file, token).ConfigureAwait(false);
        await file.FlushAsync(token).ConfigureAwait(false);
        if (file.Length != item.Size)
            throw new InvalidDataException("云盘下载长度不符。");
        if (!string.IsNullOrEmpty(item.Sha1))
        {
            file.Position = 0;
            var hash = await SHA1.HashDataAsync(file, token).ConfigureAwait(false);
            if (!Convert.ToHexString(hash).Equals(item.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("云盘下载 SHA1 校验失败。");
        }
    }

    private void TryReport(Pending job, long completed)
    {
        try { sink.Report(job.Request, job.Item.Size, completed); }
        catch (Exception) { /* 进度仅用于反馈，传输结果以 CfExecute 为准。 */ }
    }

    internal void Fail(CloudRequest request, CloudRange range, CloudFileStatus status)
    {
        try { sink.Execute(request, range, status, []); }
        catch (Exception) { /* 平台可能已撤销请求，异常不得跨过原生回调边界。 */ }
    }
}
