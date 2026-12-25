using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

// WinUI 绑定只访问展示属性。命令由 MVVM Toolkit 生成，直接传给控件。
[WinRT.GeneratedBindableCustomProperty([
    nameof(AccountNickname), nameof(AccountAvatar), nameof(AccountDisplayName), nameof(AccountButtonName),
    nameof(AccountStatus), nameof(ShowAccountStatus), nameof(IsChangingAccount), nameof(IsSignedIn), nameof(IsSignedOut),
    nameof(IsDiscovering), nameof(HasDevices), nameof(DiscoveryHint), nameof(ShowDiscoveryHint), nameof(ShowDiscoveryProgress),
    nameof(DeviceTitle), nameof(HasDeviceTitle), nameof(HasNoDeviceTitle), nameof(ShowCachedDevice),
    nameof(IsDeviceConnected), nameof(IsDeviceConnecting), nameof(IsDeviceOffline), nameof(DeviceConnectionStatus),
    nameof(CanEditFiles), nameof(ShowDropHint), nameof(HasFiles), nameof(IsReadingFiles), nameof(FileSummary),
    nameof(HasTransfers), nameof(HasNoTransfers), nameof(HasError), nameof(Error)
], [])]
public sealed partial class MainViewModel(
    ITransferAccount account,
    IDeviceCache deviceCache,
    ITransferTransport transport,
    Func<TransferDevice, DeviceSession> openDevice,
    string destination,
    Func<TransferSnapshot, CancellationToken, Task<bool>> confirm,
    Action<Action> dispatch) : ObservableObject, IAsyncDisposable
{
    private const int MaxFileCount = 1000;
    private readonly Dictionary<Guid, TransferItemViewModel> _transfersById = [];
    private readonly List<Task> _disconnecting = [];
    private TransferSession? _session;
    private CancellationTokenSource? _profileCancellation;
    private Task _profileWork = Task.CompletedTask;
    private int _updateQueued;

    public string Destination { get; } = destination;
    public ObservableCollection<FileItem> Files { get; } = [];
    public ObservableCollection<TransferItemViewModel> Transfers { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTransfers), nameof(HasNoTransfers))]
    public partial IReadOnlyList<TransferItemViewModel> RecentTransfers { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedOut), nameof(AccountStatus), nameof(ShowAccountStatus))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(RefreshCommand))]
    public partial bool IsSignedIn { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedOut), nameof(AccountStatus), nameof(ShowAccountStatus))]
    public partial bool IsChangingAccount { get; private set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountDisplayName), nameof(AccountButtonName))]
    public partial string AccountNickname { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial BitmapImage? AccountAvatar { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial TransferDevice? SelectedDevice { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDevices), nameof(ShowDiscoveryHint), nameof(ShowDiscoveryProgress))]
    public partial IReadOnlyList<TransferDevice> Devices { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<DeviceViewModel> DeviceCards { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDiscoveryHint), nameof(ShowDiscoveryProgress))]
    [NotifyPropertyChangedFor(nameof(IsDeviceConnecting), nameof(IsDeviceOffline), nameof(DeviceConnectionStatus))]
    public partial bool IsDiscovering { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiscoveryHint), nameof(ShowDiscoveryHint), nameof(DeviceConnectionStatus))]
    public partial string? DiscoveryError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFiles))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsSending { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFiles))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsReadingFiles { get; private set; }

    public bool IsSignedOut => !IsSignedIn && !IsChangingAccount;
    public string AccountDisplayName => AccountNickname.Length == 0 ? "小米账号" : AccountNickname;
    public string AccountButtonName => AccountNickname.Length == 0 ? "小米账号设置" : $"{AccountNickname} 的小米账号设置";
    public bool ShowAccountStatus => IsChangingAccount || !IsSignedIn;
    public string AccountStatus
    {
        get
        {
            if (IsChangingAccount) return "正在更新登录状态…";
            return IsSignedIn ? "已登录" : "未登录";
        }
    }

    public bool HasError => !string.IsNullOrEmpty(Error);
    public bool HasDevices => Devices.Count > 0;
    public bool HasFiles => Files.Count > 0;
    public bool ShowDropHint => Files.Count == 0;
    public bool HasTransfers => Transfers.Count > 0;
    public bool HasNoTransfers => !HasTransfers;
    public bool CanEditFiles => !IsSending && !IsReadingFiles;
    public string FileSummary => FileItem.Summary(Files);
    public bool ShowDiscoveryProgress => IsDiscovering && !HasDevices;
    public bool ShowDiscoveryHint => !IsDiscovering && (DiscoveryError is not null || !HasDevices);
    public string DiscoveryHint => DiscoveryError ?? "暂未发现设备。请确认两端已登录同一小米账号并连接同一局域网。";

    public async Task RestoreAsync(CancellationToken token)
    {
        try
        {
            if (await Task.Run(() => account.RestoreAsync(token), token))
            {
                token.ThrowIfCancellationRequested();
                await StartSessionAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            Error = "无法恢复登录，请重新扫码。";
        }
        finally
        {
            IsChangingAccount = false;
        }
    }

    public async Task SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken token)
    {
        await Task.Run(() => account.SignInAsync(showQrCode, token), token);
        token.ThrowIfCancellationRequested();
        await StartSessionAsync(token);
    }

    private async Task StartSessionAsync(CancellationToken token)
    {
        var cached = await LoadDevicesAsync(token);
        token.ThrowIfCancellationRequested();
        try
        {
            _session = new TransferSession(transport, Destination, confirm);
            _catalog = new DeviceCatalog(cached);
            UpdateDeviceSelection();
            ReadSnapshot();
            _session.Changed += OnSessionChanged;
            IsDiscovering = true;
            _session.Start();
            IsSignedIn = true;
            Error = null;
            // 扫码框关闭会取消它的令牌，账号资料应跟随整个登录会话。
            _profileCancellation = new CancellationTokenSource();
            _profileWork = LoadProfileAsync(_profileCancellation.Token);
        }
        catch (Exception)
        {
            await StopSessionAsync();
            Error = "无法启动互传，请检查下载目录与网络连接后重新登录。";
        }
    }

    private async Task LoadProfileAsync(CancellationToken token)
    {
        try
        {
            var profile = await Task.Run(() => account.GetProfileAsync(token), token);
            if (profile is null || token.IsCancellationRequested)
            {
                return;
            }

            AccountNickname = profile.Nickname;
            if (profile.Avatar.IsEmpty)
            {
                return;
            }

            using var stream = new MemoryStream(profile.Avatar.ToArray(), writable: false).AsRandomAccessStream();
            var avatar = new BitmapImage { DecodePixelWidth = 160 };
            await avatar.SetSourceAsync(stream).AsTask(token);
            token.ThrowIfCancellationRequested();
            AccountAvatar = avatar;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // 资料服务或图片解码失败时，保留已有信息和本地互传会话。
            System.Diagnostics.Trace.TraceWarning("未能加载完整的小米账号资料。");
        }
    }

    public async Task SignOutAsync()
    {
        IsChangingAccount = true;
        try
        {
            try
            {
                await StopSessionAsync();
            }
            finally
            {
                await Task.Run(account.SignOut);
            }
            Error = null;
        }
        catch (Exception)
        {
            Error = "未能完成退出登录，请重启应用后重试。";
        }
        finally
        {
            IsChangingAccount = false;
        }
    }

    private void OnSessionChanged()
    {
        // 高频进度事件合并到下一次 UI 调度，只在 UI 线程读取最新快照。
        if (Interlocked.Exchange(ref _updateQueued, 1) == 0)
        {
            dispatch(() =>
            {
                Interlocked.Exchange(ref _updateQueued, 0);
                ReadSnapshot();
            });
        }
    }

    private void ReadSnapshot()
    {
        if (_session is null)
        {
            return;
        }

        IsDiscovering = _session.IsAuthenticating;
        DiscoveryError = _session.DiscoveryError;
        var devices = _session.Devices;
        if (!Devices.SequenceEqual(devices))
        {
            var id = SelectedDevice?.Id;
            Devices = devices;
            SelectedDevice = devices.FirstOrDefault(device => device.Id == id);
            UpdateDeviceCards(devices);
            UpdateDeviceSelection();
        }

        // 会话按创建顺序追加任务，终态记录一直保留到退出登录。
        var recentChanged = false;
        foreach (var snapshot in _session.Transfers)
        {
            if (_transfersById.TryGetValue(snapshot.Id, out var item))
            {
                if (!item.IsActive)
                {
                    continue;
                }
                item.Update(snapshot);
                recentChanged |= !item.IsActive;
            }
            else
            {
                item = new TransferItemViewModel(snapshot, id => _session?.Cancel(id));
                _transfersById.Add(snapshot.Id, item);
                Transfers.Insert(0, item);
                recentChanged = true;
            }
        }

        if (!recentChanged)
        {
            return;
        }

        // 互传页保留最近两条和全部进行中的任务，进度变化只更新原有卡片。
        var recent = Transfers.Where((item, index) => index < 2 || item.IsActive).ToArray();
        if (!RecentTransfers.SequenceEqual(recent))
        {
            RecentTransfers = recent;
        }
    }

    private void UpdateDeviceCards(IReadOnlyList<TransferDevice> devices)
    {
        // 设备列表刷新或改名时保留每台设备的会话。仅完整身份匹配时才沿用开关。
        var previous = DeviceCards.ToDictionary(card => card.Device.Id, StringComparer.Ordinal);
        var current = new List<DeviceViewModel>(devices.Count);
        foreach (var device in devices)
        {
            if (previous.Remove(device.Id, out var card)) card.Device = device;
            else card = new DeviceViewModel(device, openDevice(device));
            current.Add(card);
        }
        _disconnecting.RemoveAll(task => task.IsCompletedSuccessfully);
        foreach (var removed in previous.Values)
            _disconnecting.Add(removed.DisposeAsync().AsTask());
        DeviceCards = current;
    }

    [RelayCommand(CanExecute = nameof(IsSignedIn))]
    private void Refresh()
    {
        IsDiscovering = true;
        DiscoveryError = null;
        _cacheWrite = SaveDevicesAsync(_cacheWrite);
        _session?.Refresh();
    }

    public async Task AddFilesAsync(IEnumerable<string> paths, CancellationToken token)
    {
        if (!CanEditFiles)
        {
            return;
        }

        IsReadingFiles = true;
        try
        {
            var known = Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newPaths = paths.Where(known.Add).ToArray();
            var additions = newPaths.Where(Path.IsPathFullyQualified).ToArray();
            if (Files.Count + additions.Length > MaxFileCount)
            {
                Error = $"每次最多发送 {MaxFileCount} 个文件，请分批选择。";
                return;
            }
            var files = await Task.Run(() => ReadFiles(additions, token), token);
            token.ThrowIfCancellationRequested();
            foreach (var file in files)
            {
                Files.Add(file);
            }
            FilesChanged();
            Error = files.Count != newPaths.Length
                ? "已跳过文件夹或无法读取的项目，请选择可访问的文件。"
                : null;
        }
        finally
        {
            IsReadingFiles = false;
        }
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // 拖放时可能同时包含目录、失效的快捷方式或不可访问的文件。
            }
        }
        return files;
    }

    private void RemoveFile(FileItem file)
    {
        if (CanEditFiles && Files.Remove(file))
        {
            FilesChanged();
        }
    }

    private void FilesChanged()
    {
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(ShowDropHint));
        OnPropertyChanged(nameof(FileSummary));
        SendCommand.NotifyCanExecuteChanged();
    }

    private bool CanSend => IsSignedIn && SelectedDevice is not null && HasFiles && CanEditFiles;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync(CancellationToken token)
    {
        if (!CanSend || _session is null || SelectedDevice is null)
        {
            return;
        }

        IsSending = true;
        Error = null;
        try
        {
            var paths = Files.Select(file => file.Path).ToArray();
            var result = await _session.SendAsync(SelectedDevice, paths, token);
            if (result.Progress.Phase == TransferPhase.Completed)
            {
                Files.Clear();
                FilesChanged();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            Error = "无法发送，请检查文件和设备连接后重试。";
        }
        finally
        {
            IsSending = false;
        }
    }

    private async Task StopSessionAsync()
    {
        if (_session is not { } session)
        {
            return;
        }

        session.Changed -= OnSessionChanged;
        _session = null;
        using var profileCancellation = _profileCancellation;
        _profileCancellation = null;
        var cancelProfile = profileCancellation?.CancelAsync() ?? Task.CompletedTask;
        AccountNickname = string.Empty;
        AccountAvatar = null;
        IsSignedIn = false;
        SendCommand.Cancel();
        UpdateDeviceCards([]);
        Devices = [];
        _catalog = new DeviceCatalog();
        UpdateDeviceSelection();
        try
        {
            await Task.WhenAll(session.DisposeAsync().AsTask(), cancelProfile, _profileWork,
                SaveDevicesAsync(_cacheWrite), Task.WhenAll(_disconnecting));
        }
        finally
        {
            _cacheWrite = Task.FromResult<DeviceCacheSnapshot?>(null);
            _disconnecting.Clear();
            _profileWork = Task.CompletedTask;
            if (SendCommand.ExecutionTask is { } sending)
                await sending;
            SelectedDevice = null;
            _transfersById.Clear();
            Transfers.Clear();
            RecentTransfers = [];
        }
    }

    public async ValueTask DisposeAsync() => await StopSessionAsync();
}
