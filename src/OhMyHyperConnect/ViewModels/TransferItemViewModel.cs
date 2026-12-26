using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

[WinRT.GeneratedBindableCustomProperty]
public sealed partial class TransferItemViewModel : ObservableObject
{
    private TransferSnapshot _snapshot;

    public TransferItemViewModel(TransferSnapshot snapshot, Action<Guid> cancel)
    {
        _snapshot = snapshot;
        CancelCommand = new RelayCommand(() => cancel(snapshot.Id));
    }

    private TransferProgress Progress => _snapshot.Progress;
    private bool Sending => Direction == TransferDirection.Send;
    internal TransferDirection Direction => _snapshot.Direction;
    internal TransferPhase Phase => Progress.Phase;
    internal string DeviceId => _snapshot.Device.StableId;
    internal string? Destination => _snapshot.Destination;
    public Guid Id => _snapshot.Id;
    public IRelayCommand CancelCommand { get; }
    public string Title => Sending ? $"发送到 {_snapshot.Device.Name}" : $"来自 {_snapshot.Device.Name}";
    public string Glyph => Sending ? "\uE898" : "\uE896";
    public bool IsActive => !_snapshot.IsFinished;
    public bool Failed => Progress.Phase == TransferPhase.Failed;
    public bool Received => !Sending && Progress.Phase == TransferPhase.Completed;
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
        var reachedEnd = Percent >= 100;
        _snapshot = snapshot;
        if (previous.Phase != Progress.Phase || previous.TotalBytes != Progress.TotalBytes)
        {
            OnPropertyChanged(string.Empty);
            return;
        }

        if (previous.CurrentFile != Progress.CurrentFile)
        {
            OnPropertyChanged(nameof(FileDescription));
        }
        if (previous.BytesTransferred != Progress.BytesTransferred)
        {
            OnPropertyChanged(nameof(Percent));
            OnPropertyChanged(nameof(ProgressText));
            if (reachedEnd != (Percent >= 100))
            {
                OnPropertyChanged(nameof(Status));
            }
        }
    }
}
