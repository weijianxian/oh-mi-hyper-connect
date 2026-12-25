using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

/// <summary>本次登录内同一台设备的发送清单和任务状态。连接变化时重新绑定目标。</summary>
[WinRT.GeneratedBindableCustomProperty([
    nameof(HasFiles), nameof(FileSummary), nameof(CanEditFiles), nameof(IsReadingFiles)
], [])]
public sealed partial class FileSendViewModel(TransferSession transfers, Action<string?> reportFileError)
    : ObservableObject
{
    private const int MaxFileCount = 1000;
    private CancellationTokenSource? _reading;

    internal ObservableCollection<FileItem> Files { get; } = [];
    public bool HasFiles => Files.Count != 0;
    public string FileSummary => FileItem.Summary(Files);
    public bool CanEditFiles => Target != null && !IsReadingFiles && !IsSending;
    private bool CanSend => CanEditFiles && HasFiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFiles))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    internal partial TransferDevice? Target { get; set; }

    partial void OnTargetChanging(TransferDevice? oldValue, TransferDevice? newValue)
    {
        // 选取和拖放只对当时的连接有效，已经提交的任务由 TransferSession 管理。
        if (oldValue?.Id != newValue?.Id) _reading?.Cancel();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFiles))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsReadingFiles { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFiles))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsSending { get; private set; }

    internal async Task SelectFilesAsync(IEnumerable<string> paths, bool sendImmediately, CancellationToken token)
    {
        if (!CanEditFiles) return;

        // 拖放和设备页快速发送只处理本次文件，互传页中已选的文件仍由用户单独确认。
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!sendImmediately) known.UnionWith(Files.Select(item => item.Path));
        var selected = paths.Where(known.Add).ToArray();
        var additions = selected.Where(Path.IsPathFullyQualified).ToArray();
        if (additions.Length + (sendImmediately ? 0 : Files.Count) > MaxFileCount)
        {
            reportFileError($"每次最多发送 {MaxFileCount} 个文件，请分批选择。");
            return;
        }

        using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        _reading = reading;
        IsReadingFiles = true;
        List<FileItem> files;
        try
        {
            files = await Task.Run(() => ReadFiles(additions, reading.Token), reading.Token);
            reading.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested && !token.IsCancellationRequested)
        {
            reportFileError("目标设备已断开，请重新选择文件。");
            return;
        }
        finally
        {
            _reading = null;
            IsReadingFiles = false;
        }

        reportFileError(files.Count != selected.Length
            ? "已跳过文件夹或无法读取的项目，请选择可访问的文件。"
            : null);
        if (files.Count == 0) return;
        if (sendImmediately)
        {
            await SendFilesAsync(files, token);
            return;
        }
        foreach (var file in files) Files.Add(file);
        FilesChanged();
    }

    private List<FileItem> ReadFiles(string[] paths, CancellationToken token)
    {
        var files = new List<FileItem>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                files.Add(new FileItem(new TransferFile(info.Name, info.Length), info.FullName, RemoveFile));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                // 跳过文件夹、失效快捷方式和无法访问的文件。
            }
        }
        return files;
    }

    private void RemoveFile(FileItem file)
    {
        if (CanEditFiles && Files.Remove(file)) FilesChanged();
    }

    private void FilesChanged()
    {
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(FileSummary));
        SendCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync(CancellationToken token)
    {
        if (!CanSend) return;
        reportFileError(null);
        if (await SendFilesAsync(Files, token))
        {
            Files.Clear();
            FilesChanged();
        }
    }

    private async Task<bool> SendFilesAsync(IReadOnlyList<FileItem> files, CancellationToken token)
    {
        if (!CanEditFiles || Target is not { } target) return false;
        if (!transfers.Devices.Any(item => item.Id == target.Id))
        {
            reportFileError("目标设备已离线，请重新连接后发送。");
            return false;
        }

        IsSending = true;
        try
        {
            var paths = files.Select(file => file.Path).ToArray();
            var result = await transfers.SendAsync(target, paths, token);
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
            IsSending = false;
        }
    }
}
