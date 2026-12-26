using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

/// <summary>本次登录内同一台设备的发送清单和任务状态。连接变化时重新绑定目标。</summary>
[WinRT.GeneratedBindableCustomProperty([
    nameof(HasFiles), nameof(FileSummary), nameof(CanEditFiles), nameof(IsReadingFiles),
    nameof(CanSend), nameof(Notice), nameof(HasNotice)
], [])]
public sealed partial class FileSendViewModel(TransferSession transfers, Action<string?> reportFileError)
    : ObservableObject
{
    private readonly TransferSession _session = transfers;
    private CancellationTokenSource? _reading;
    private object? _batchOwner;
    private long _connectionVersion;

    internal ObservableCollection<FileItem> Files { get; } = [];
    public bool HasFiles => Files.Count != 0;
    public string FileSummary => FileItem.Summary(Files);
    public bool CanEditFiles => CanReadFiles(null);
    public bool CanSend => CanEditFiles && HasFiles;
    public bool HasNotice => Notice.Length != 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string Notice { get; private set; } = "";

    internal TransferDevice? Target
    {
        get;
        set
        {
            // 值相等的设备描述也可能来自新连接，须在属性去重之前判断代次。
            if (ReferenceEquals(field, value)) return;
            var changed = field?.IsSameConnection(value) != true;
            field = value;
            if (changed)
            {
                _connectionVersion++;
                _reading?.Cancel();
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanEditFiles));
            OnPropertyChanged(nameof(CanSend));
            SendCommand.NotifyCanExecuteChanged();
            ClearFilesCommand.NotifyCanExecuteChanged();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFiles), nameof(CanSend))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(ClearFilesCommand), nameof(CancelReadingCommand))]
    public partial bool IsReadingFiles { get; private set; }

    public bool IsSending => _batchOwner != null;

    private bool CanReadFiles(object? owner) => Target != null && !IsReadingFiles && _batchOwner == owner;

    private static void SetBatchOwner(FileSendViewModel[] members, object? owner)
    {
        // 同步通知可能触发另一次发送。先一次性更新所有成员，再刷新按钮和命令。
        foreach (var member in members) member._batchOwner = owner;
        foreach (var member in members)
        {
            member.OnPropertyChanged(nameof(IsSending));
            member.OnPropertyChanged(nameof(CanEditFiles));
            member.OnPropertyChanged(nameof(CanSend));
            member.SendCommand.NotifyCanExecuteChanged();
            member.ClearFilesCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(IsReadingFiles))]
    private void CancelReading() => _reading?.Cancel();

    internal Task SelectFilesAsync(IEnumerable<string> paths, bool sendImmediately, CancellationToken token) =>
        SelectFilesAsync(_ => Task.FromResult(paths.Take(FileSelection.MaxEntries + 1).ToArray()),
            sendImmediately, null, token);

    internal async Task<TransferSnapshot?> SelectFilesAsync(Func<CancellationToken, Task<string[]>> readPaths,
        bool sendImmediately, Func<FileSelection, CancellationToken, Task<bool>>? preview,
        CancellationToken token, Action? submitted = null, Action<FileSelection>? queued = null)
    {
        DiagnosticLog.Info("Transfer",
            $"准备选择文件：立即发送={sendImmediately}，已有待发={Files.Count}。");
        // 拖放和设备页快速发送只处理本次文件，待发列表由用户单独确认。
        FileSelection? selection = null;
        var ready = await ReadAsync(async ct =>
        {
            var paths = await readPaths(ct);
            ct.ThrowIfCancellationRequested();
            if (paths.Length == 0) return;
            if (paths.Length > FileSelection.MaxEntries) throw FileSelection.TooManyEntries();
            FileItem[] existing = sendImmediately ? [] : [.. Files];
            var batch = await Task.Run(() =>
                FileSelection.Read(paths, existing, sendImmediately ? null : RemoveFile, ct,
                    includeQueuedResults: queued != null && !sendImmediately), ct);
            ct.ThrowIfCancellationRequested();
            if (sendImmediately && batch.NeedsPreview)
            {
                if (preview == null)
                    throw new FileSelectionException("请先添加到待发列表，核对文件后再发送。");
                if (!await preview(batch, ct)) return;
            }
            selection = batch;
        }, token);
        if (!ready || selection == null) return null;
        if (DiagnosticLog.Enabled)
            DiagnosticLog.Info("Transfer",
                $"文件选择完成：{selection.Files.Count} 个文件，合计 {selection.Files.Sum(file => file.Size)} 字节。");
        if (sendImmediately)
        {
            var result = await SendBatchCoreAsync(selection.Files, [this], fromQueue: false, token, submitted);
            return result.Single;
        }
        if (selection.Files.Count != 0)
        {
            foreach (var file in selection.Files) Files.Add(file);
            FilesChanged(selection.Skipped);
            DiagnosticLog.Info("Transfer", $"已加入待发列表：共 {Files.Count} 个文件。");
        }
        queued?.Invoke(selection);
        return null;
    }

    private async Task<bool> ReadAsync(Func<CancellationToken, Task> read, CancellationToken token, object? owner = null)
    {
        if (!CanReadFiles(owner) || token.IsCancellationRequested) return false;
        var version = _connectionVersion;
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        _reading = reading;
        try
        {
            IsReadingFiles = true;
            reportFileError(null);
            await read(reading.Token);
            reading.Token.ThrowIfCancellationRequested();
            if (Connected(version)) return true;
            reportFileError("目标设备已断开，请重新选择。");
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested)
        {
            if (!token.IsCancellationRequested && version != _connectionVersion)
                reportFileError("目标设备已断开，请重新选择文件。");
        }
        catch (FileSelectionException error)
        {
            DiagnosticLog.Warning("Transfer", "文件选择失败。");
            reportFileError(error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            DiagnosticLog.Exception("Transfer", "读取待发送文件失败", error);
            reportFileError("文件已不可用，请检查文件权限和路径后重新选择。");
        }
        finally
        {
            _reading = null;
            IsReadingFiles = false;
        }
        return false;
    }

    private bool Connected(long version) =>
        version == _connectionVersion && Target is { } target &&
        _session.Devices.Any(target.IsSameConnection);

    private void RemoveFile(FileItem file)
    {
        if (CanEditFiles && Files.Remove(file)) FilesChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private void ClearFiles()
    {
        if (!CanSend) return;
        Files.Clear();
        FilesChanged();
    }

    private void FilesChanged(string skipped = "")
    {
        _queuedBatchTask = null;
        Notice = FileSelection.Describe(Files) + skipped;
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(FileSummary));
        OnPropertyChanged(nameof(CanSend));
        SendCommand.NotifyCanExecuteChanged();
        ClearFilesCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private Task SendAsync(CancellationToken token) =>
        SendBatchAsync(Files.ToArray(), [this], fromQueue: true, token);

    internal async Task<bool> SendBatchAsync(IReadOnlyList<FileItem> files,
        IReadOnlyList<FileSendViewModel> recipients, bool fromQueue, CancellationToken token,
        FileSendHistory.Batch? retry = null, Func<bool>? isCurrent = null)
    {
        var result = await SendBatchCoreAsync(files, recipients, fromQueue, token, null, retry, isCurrent);
        return result.Completed;
    }

    // 快速发送直接返回本次任务的终态，其他并发任务或历史列表刷新不会影响结果。
    private async Task<(bool Completed, TransferSnapshot? Single)> SendBatchCoreAsync(IReadOnlyList<FileItem> files,
        IReadOnlyList<FileSendViewModel> recipients, bool fromQueue, CancellationToken token, Action? submitted,
        FileSendHistory.Batch? retry = null, Func<bool>? isCurrent = null)
    {
        if (!CanEditFiles || files.Count == 0 || recipients.Count == 0 || token.IsCancellationRequested)
            return (false, null);
        DiagnosticLog.Info("Transfer",
            $"提交发送：{files.Count} 个文件，{recipients.Count} 台设备，来自待发列表={fromQueue}。");
        if (fromQueue && !Files.SequenceEqual(files))
        {
            reportFileError("待发送列表已变化，请重新选择设备。");
            return (false, null);
        }

        var generation = History?.Generation ?? 0;
        var sourceVersion = _connectionVersion;
        var targets = recipients.Distinct()
            .Select(sender => (Sender: sender, Version: sender._connectionVersion, Device: sender.Target))
            .ToArray();
        if (targets.Any(item => item.Device == null || item.Sender._session != _session || !item.Sender.CanEditFiles) ||
            targets.DistinctBy(item => item.Device!.StableId, StringComparer.Ordinal).Count() != targets.Length)
        {
            reportFileError("所选设备已断开或正在处理其他文件，请重新选择设备。");
            return (false, null);
        }

        // 待发列表所属设备可以不在接收方中。文件复核、并行发送及结果登记共用一次占用。
        var members = targets.Select(item => item.Sender).Append(this).Distinct().ToArray();
        var owner = new object();
        try
        {
            SetBatchOwner(members, owner);
            await using var sources = new FileSendSources();
            if (!await ReadAsync(ct => Task.Run(() => sources.Verify(files, ct), ct), token, owner) ||
                token.IsCancellationRequested || generation != (History?.Generation ?? 0)) return (false, null);
            if (_batchOwner != owner || !Connected(sourceVersion) ||
                targets.Any(item => item.Sender._batchOwner != owner || !item.Sender.Connected(item.Version)))
            {
                reportFileError("所选设备已断开，请重新选择设备。");
                return (false, null);
            }

            var paths = files.Select(file => file.Path).ToArray();
            var current = isCurrent?.Invoke() != false;
            var claim = current && retry != null
                ? History?.BeginRetry(retry, files, targets.Select(item => item.Device!)) : null;
            if (!current || (retry != null && claim == null))
            {
                reportFileError("传输记录已变化，请重新选择。");
                return (false, null);
            }

            TransferSnapshot?[] results;
            using (claim)
            {
                submitted?.Invoke();
                results = await Task.WhenAll(targets.Select(item => SendOneAsync(item.Device!, paths, claim)));
            }
            foreach (var result in results)
            {
                if (result is null)
                    DiagnosticLog.Warning("Transfer", "发送未提交。");
                else if (result.Progress.Phase == TransferPhase.Completed)
                    DiagnosticLog.Info("Transfer",
                        $"发送完成：{result.Files.Count} 个文件，{result.Duration?.TotalMilliseconds ?? 0:0} ms。");
                else if (result.Progress.Phase == TransferPhase.Failed)
                    DiagnosticLog.Error("Transfer", "发送失败。");
                else
                    DiagnosticLog.Warning("Transfer", $"发送结束：{result.Progress.Phase}。");
            }
            var failedTask = History?.Remember(generation, files, results, retry);
            var completed = results.Count(result => result?.Progress.Phase == TransferPhase.Completed);
            var allCompleted = completed == targets.Length;
            if (_batchOwner == owner && generation == (History?.Generation ?? 0) && fromQueue && Files.SequenceEqual(files))
            {
                if (targets.Length > 1) _queuedBatchTask = failedTask;
                if (allCompleted && targets.Any(item => item.Sender == this))
                {
                    Files.Clear();
                    FilesChanged();
                }
            }
            if (!allCompleted && targets.Length > 1 && !token.IsCancellationRequested &&
                generation == (History?.Generation ?? 0))
                reportFileError(DescribeIncompleteBatch(results, completed, failedTask.HasValue));
            return (allCompleted, results.Length == 1 ? results[0] : null);
        }
        finally
        {
            SetBatchOwner(members.Where(member => member._batchOwner == owner).ToArray(), null);
        }

        async Task<TransferSnapshot?> SendOneAsync(TransferDevice target, string[] paths, FileSendHistory.RetryClaim? claim)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (claim?.CanSubmit(target.StableId) == false) return null;
                DiagnosticLog.Info("Transfer", $"开始发送：{paths.Length} 个文件。");
                var sending = _session.SendAsync(target, paths, token);
                // 核心返回 Task 时已登记独立的任务 ID。随后拒收、取消或异常都由新任务负责。
                claim?.Submitted(target.StableId);
                return await sending;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception error)
            {
                DiagnosticLog.Exception("Transfer", "发送文件异常", error);
                reportFileError("无法发送，请检查文件和设备连接后重试。");
                return null;
            }
        }
    }
}
