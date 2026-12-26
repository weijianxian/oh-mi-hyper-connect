using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

[WinRT.GeneratedBindableCustomProperty]
public sealed partial class TransferItemViewModel : ObservableObject
{
    private TransferSnapshot _snapshot;
    private (long Timestamp, long Bytes)? _firstSample;
    private decimal? _bytesPerSecond;

    public TransferItemViewModel(TransferSnapshot snapshot, Action<Guid> cancel)
    {
        _snapshot = snapshot;
        MeasureRate();
        CancelCommand = new RelayCommand(() => cancel(Id));
    }

    internal TransferProgress Progress => _snapshot.Progress;
    private bool Sending => Direction == TransferDirection.Send;
    internal TransferDirection Direction => _snapshot.Direction;
    internal TransferPhase Phase => Progress.Phase;
    internal bool DetailsExpanded { get; set; }
    internal string DeviceId => _snapshot.Device.StableId;
    internal string? Destination => _snapshot.Destination;
    internal IReadOnlyList<string> ReceivedPaths => _snapshot.ReceivedPaths;
    internal IReadOnlyList<ReceivedFile> ReceivedFiles => _snapshot.ReceivedFiles;
    internal IReadOnlyList<TransferFile> Files => _snapshot.Files;
    public Guid Id => _snapshot.Id;
    public IRelayCommand CancelCommand { get; }
    public string Title => Sending ? $"发送到 {_snapshot.Device.Name}" : $"来自 {_snapshot.Device.Name}";
    public string Glyph => Sending ? "\uE898" : "\uE896";
    public bool IsActive => !_snapshot.IsFinished;
    public bool Failed => Progress.Phase == TransferPhase.Failed;
    public bool Received => !Sending && !string.IsNullOrWhiteSpace(Destination) &&
        (Phase == TransferPhase.Completed || ReceivedPaths.Count > 0);
    public bool Indeterminate => Progress.Phase != TransferPhase.Transferring || Progress.TotalBytes <= 0;
    public double Percent => Progress.TotalBytes > 0
        ? Math.Clamp(100d * Progress.BytesTransferred / Progress.TotalBytes, 0, 100)
        : 0;

    public string FileDescription
    {
        get
        {
            var files = _snapshot.Files;
            if (IsActive && !string.IsNullOrWhiteSpace(Progress.CurrentFile))
            {
                return Progress.CurrentFile;
            }
            return files.Count switch
            {
                0 => string.Empty,
                1 => files[0].Name,
                _ => $"{files[0].Name} 等 {files.Count} 个文件"
            };
        }
    }

    public string Status => Progress.Phase switch
    {
        TransferPhase.Preparing => "正在准备",
        TransferPhase.WaitingForConfirmation => Sending ? "等待对方确认" : "等待你确认",
        TransferPhase.Transferring when Percent >= 100 => Sending ? "等待对方完成" : "正在完成接收",
        TransferPhase.Transferring => Sending ? "正在发送" : "正在接收",
        TransferPhase.Verifying => Sending ? "等待对方校验" : "正在校验",
        TransferPhase.Completed => "已完成",
        TransferPhase.Declined => Sending ? "对方已拒绝" : "已拒绝",
        TransferPhase.Cancelled => _snapshot.Error ?? "已取消",
        TransferPhase.Failed => "传输失败",
        _ => string.Empty
    };

    public string ProgressText
    {
        get
        {
            if (Progress.Phase == TransferPhase.Transferring && Progress.TotalBytes > 0)
            {
                return $"{Math.Floor(Percent)}%  ·  {FileItem.FormatSize(Progress.BytesTransferred)} / {FileItem.FormatSize(Progress.TotalBytes)}";
            }
            return Sending && Progress.TotalBytes == 0 && Progress.Phase != TransferPhase.Completed
                ? string.Empty
                : FileItem.FormatSize(Progress.TotalBytes);
        }
    }

    public string HistoryProgress => (Phase is TransferPhase.Failed or TransferPhase.Cancelled) && Progress.TotalBytes > 0
        ? $"{FileItem.FormatSize(Progress.BytesTransferred)} / {FileItem.FormatSize(Progress.TotalBytes)}"
        : ProgressText;

    public string Timing
    {
        get
        {
            var started = _snapshot.StartedAt?.ToLocalTime().ToString("yyyy/M/d HH:mm:ss");
            if (_bytesPerSecond is { } rate)
            {
                var speed = $"平均 {FileItem.FormatSize(rate)}/s";
                return started == null ? speed : $"{started}  ·  {speed}";
            }
            if (_snapshot.Duration is not { } duration) return started ?? "";
            var elapsed = duration.TotalSeconds switch
            {
                < 1 => "不足 1 秒",
                < 60 => $"{(int)duration.TotalSeconds} 秒",
                < 3600 => $"{duration.Minutes} 分 {duration.Seconds} 秒",
                _ => $"{(int)duration.TotalHours} 小时 {duration.Minutes} 分"
            };
            return started == null ? $"用时 {elapsed}" : $"{started}  ·  用时 {elapsed}";
        }
    }

    // UI 会合并进度通知。用实际看到的首个文件样本作基线，排除准备和等待确认的时间。
    private void MeasureRate()
    {
        _bytesPerSecond = null;
        if (Phase != TransferPhase.Transferring || string.IsNullOrEmpty(Progress.CurrentFile) ||
            Progress.TotalBytes <= Progress.BytesTransferred) return;
        if (_firstSample is not { } first)
        {
            _firstSample = (Stopwatch.GetTimestamp(), Progress.BytesTransferred);
            return;
        }
        var elapsed = Stopwatch.GetElapsedTime(first.Timestamp);
        var bytes = Progress.BytesTransferred - first.Bytes;
        if (elapsed.TotalMilliseconds >= 500 && bytes > 0)
            _bytesPerSecond = bytes / (decimal)elapsed.TotalSeconds;
    }

    internal bool Matches(string query) => query.Length == 0 ||
        _snapshot.Device.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Files.Any(file => file.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
        ReceivedPaths.Any(path => Path.GetFileName(path.AsSpan()).Contains(query, StringComparison.OrdinalIgnoreCase));

    // 旧适配器准备发送时只提供文件名，多文件的总大小不能分摊到单个文件。
    internal bool HasFileSizes => !Sending || Files.Any(file => file.Size > 0) ||
        Progress.TotalBytes == 0 && (Phase is TransferPhase.WaitingForConfirmation or TransferPhase.Transferring
            or TransferPhase.Verifying or TransferPhase.Completed);

    internal Dictionary<string, string>? SavedByName()
    {
        if (!Received || ReceivedPaths.Count == 0 || ReceivedPaths.Count != Files.Count) return null;
        var saved = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Files.Count == 1)
        {
            saved.Add(Files[0].Name, ReceivedPaths[0]);
            return saved;
        }
        // 文件流可能乱序。同名、改名或仅部分接收时，单列实际落盘结果，避免把路径配给另一项。
        foreach (var path in ReceivedPaths)
            if (!saved.TryAdd(Path.GetFileName(path), path)) return null;
        return saved.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(Files.Select(file => file.Name)) ? saved : null;
    }

    public string Error => _snapshot.Error ?? (Sending
        ? "请检查设备连接和文件是否可读，然后重新发送。"
        : "请检查设备连接和可用磁盘空间，再请对方重新发送。");

    public void Update(TransferSnapshot snapshot)
    {
        if (_snapshot == snapshot)
        {
            return;
        }

        var previous = Progress;
        var filesChanged = !ReferenceEquals(Files, snapshot.Files);
        var reachedEnd = Percent >= 100;
        var previousRate = _bytesPerSecond;
        _snapshot = snapshot;
        MeasureRate();
        if (filesChanged || previous.Phase != Progress.Phase || previous.TotalBytes != Progress.TotalBytes)
        {
            OnPropertyChanged(string.Empty);
            return;
        }

        if (previous.CurrentFile != Progress.CurrentFile)
        {
            OnPropertyChanged(nameof(FileDescription));
        }
        if (previousRate != _bytesPerSecond) OnPropertyChanged(nameof(Timing));
        if (previous.BytesTransferred != Progress.BytesTransferred)
        {
            OnPropertyChanged(nameof(Percent));
            OnPropertyChanged(nameof(ProgressText));
            OnPropertyChanged(nameof(HistoryProgress));
            if (reachedEnd != (Percent >= 100))
            {
                OnPropertyChanged(nameof(Status));
            }
        }
    }
}
