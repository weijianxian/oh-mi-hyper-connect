using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OhMyHyperConnect.Core.Transfers;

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
    private long _connectionVersion;

    internal ObservableCollection<FileItem> Files { get; } = [];
    public bool HasFiles => Files.Count != 0;
    public string FileSummary => FileItem.Summary(Files);
    public bool CanEditFiles => Target != null && !IsReadingFiles && !IsSending;
    public bool CanSend => CanEditFiles && HasFiles;
    public bool HasNotice => Notice.Length != 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string Notice { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFiles), nameof(CanSend))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(ClearFilesCommand))]
    internal partial TransferDevice? Target { get; set; }

    partial void OnTargetChanging(TransferDevice? oldValue, TransferDevice? newValue)
    {
        // 选取和拖放只对当时的连接有效，已经提交的任务由 TransferSession 管理。
        if (oldValue?.Id == newValue?.Id && oldValue?.StableId == newValue?.StableId) return;
        _connectionVersion++;
        _reading?.Cancel();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFiles), nameof(CanSend))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(ClearFilesCommand), nameof(CancelReadingCommand))]
    public partial bool IsReadingFiles { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFiles), nameof(CanSend))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(ClearFilesCommand))]
    public partial bool IsSending { get; private set; }

    [RelayCommand(CanExecute = nameof(IsReadingFiles))]
    private void CancelReading() => _reading?.Cancel();

    internal Task SelectFilesAsync(IEnumerable<string> paths, bool sendImmediately, CancellationToken token) =>
        SelectFilesAsync(_ => Task.FromResult(paths.Take(FileSelection.MaxEntries + 1).ToArray()),
            sendImmediately, null, token);

    internal async Task SelectFilesAsync(Func<CancellationToken, Task<string[]>> readPaths, bool sendImmediately,
        Func<FileSelection, CancellationToken, Task<bool>>? preview, CancellationToken token)
    {
        // 拖放和设备页快速发送只处理本次文件，待发列表由用户单独确认。
        FileSelection? selection = null;
        var ready = await ReadAsync(async ct =>
        {
            var paths = await readPaths(ct);
            ct.ThrowIfCancellationRequested();
            if (paths.Length == 0) return;
            if (paths.Length > FileSelection.MaxEntries) throw FileSelection.TooManyEntries();
            FileItem[] queued = sendImmediately ? [] : [.. Files];
            var batch = await Task.Run(() =>
                FileSelection.Read(paths, queued, sendImmediately ? null : RemoveFile, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (sendImmediately && batch.NeedsPreview)
            {
                if (preview == null)
                    throw new FileSelectionException("请先添加到待发列表，核对文件后再发送。");
                if (!await preview(batch, ct)) return;
            }
            selection = batch;
        }, token);
        if (!ready || selection == null) return;
        if (sendImmediately)
        {
            await SendBatchAsync(selection.Files, [this], fromQueue: false, token);
            return;
        }
        foreach (var file in selection.Files) Files.Add(file);
        FilesChanged(selection.Skipped);
    }

    private async Task<bool> ReadAsync(Func<CancellationToken, Task> read, CancellationToken token)
    {
        if (!CanEditFiles || token.IsCancellationRequested) return false;
        var version = _connectionVersion;
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        _reading = reading;
        IsReadingFiles = true;
        reportFileError(null);
        try
        {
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
            reportFileError(error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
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
        _session.Devices.Any(item => item.Id == target.Id && item.StableId == target.StableId);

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
        IReadOnlyList<FileSendViewModel> recipients, bool fromQueue, CancellationToken token)
    {
        if (!CanEditFiles || files.Count == 0 || recipients.Count == 0 || token.IsCancellationRequested)
            return false;
        if (fromQueue && !Files.SequenceEqual(files))
        {
            reportFileError("待发送列表已变化，请重新选择设备。");
            return false;
        }

        var targets = recipients.Distinct()
            .Select(sender => (Sender: sender, Version: sender._connectionVersion, Device: sender.Target))
            .ToArray();
        await using var sources = new FileSendSources();
        if (!await ReadAsync(ct => Task.Run(() => sources.Verify(files, ct), ct), token)) return false;
        if (token.IsCancellationRequested) return false;
        if (targets.Any(item => item.Device == null || item.Sender._session != _session || !item.Sender.CanEditFiles ||
            !item.Sender.Connected(item.Version)))
        {
            reportFileError("所选设备已断开或正在处理其他文件，请重新选择设备。");
            return false;
        }

        // 所有目标均通过检查后再提交。每台设备都有独立的任务 ID、取消入口和结果。
        var paths = files.Select(file => file.Path).ToArray();
        foreach (var item in targets) item.Sender.IsSending = true;
        try
        {
            var results = await Task.WhenAll(targets.Select(item => SendOneAsync(item.Sender, item.Device!)));
            var completed = results.Count(success => success);
            if (completed < targets.Length)
            {
                if (targets.Length > 1 && !token.IsCancellationRequested)
                    reportFileError($"已送达 {completed}/{targets.Length} 台设备。请查看传输记录，按需重选未完成的设备。");
                return false;
            }
            if (fromQueue && recipients.Contains(this))
            {
                Files.Clear();
                FilesChanged();
            }
            return true;
        }
        finally
        {
            if (recipients.Contains(this)) IsSending = false;
        }

        async Task<bool> SendOneAsync(FileSendViewModel sender, TransferDevice target)
        {
            try
            {
                var result = await _session.SendAsync(target, paths, token);
                return result.Progress.Phase == TransferPhase.Completed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception)
            {
                reportFileError("无法发送，请检查文件和设备连接后重试。");
                return false;
            }
            finally
            {
                if (sender != this) sender.IsSending = false;
            }
        }
    }
}
