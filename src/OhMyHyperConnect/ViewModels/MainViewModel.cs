using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Devices;

namespace OhMyHyperConnect.ViewModels;

// WinUI 绑定只访问展示属性。命令由 MVVM Toolkit 生成，直接传给控件。
[WinRT.GeneratedBindableCustomProperty([
    nameof(AccountNickname), nameof(AccountAvatar), nameof(AccountDisplayName), nameof(AccountButtonName),
    nameof(AccountStatus), nameof(ShowAccountStatus), nameof(IsChangingAccount), nameof(IsSignedIn), nameof(IsSignedOut),
    nameof(Destination), nameof(CanUseReceiveFolder), nameof(AutoReceive), nameof(CanChangeAutoReceive),
    nameof(IsDiscovering), nameof(HasDevices), nameof(DiscoveryHint), nameof(ShowDiscoveryHint), nameof(ShowDiscoveryProgress),
    nameof(DeviceTitle), nameof(HasDeviceTitle), nameof(HasNoDeviceTitle), nameof(ShowCachedDevice),
    nameof(RememberedClipboardEnabled), nameof(RememberedNotificationsEnabled), nameof(RememberedLocalRingEnabled),
    nameof(IsDeviceConnected), nameof(IsDeviceConnecting), nameof(IsDeviceOffline), nameof(DeviceConnectionStatus),
    nameof(HasTransfers), nameof(HasNoTransfers), nameof(HasError), nameof(Error)
], [])]
public sealed partial class MainViewModel(
    ITransferAccount account,
    IDeviceCache deviceCache,
    IReceiveSettingsStore receiveSettings,
    ITransferTransport transport,
    Func<TransferDevice, DeviceSession> openDevice,
    string destination,
    Func<TransferSnapshot, CancellationToken, Task<bool>> confirm,
    Action<Action> dispatch) : ObservableObject, IAsyncDisposable
{
    private readonly Dictionary<Guid, TransferItemViewModel> _transfersById = [];
    private readonly Dictionary<string, FileSendViewModel> _senders = new(StringComparer.Ordinal);
    private readonly List<(string StableId, Task Work)> _disconnecting = [];
    private readonly LocalRingAudio _localRingAudio = new();
    private TransferSession? _session;
    private CancellationTokenSource? _profileCancellation;
    private Task _profileWork = Task.CompletedTask;
    private int _updateQueued;

    public ObservableCollection<TransferItemViewModel> Transfers { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTransfers), nameof(HasNoTransfers))]
    public partial IReadOnlyList<TransferItemViewModel> RecentTransfers { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedOut), nameof(AccountStatus), nameof(ShowAccountStatus))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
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
    public bool HasTransfers => Transfers.Count > 0;
    public bool HasNoTransfers => !HasTransfers;
    public bool ShowDiscoveryProgress => IsDiscovering && !HasDevices;
    public bool ShowDiscoveryHint => !IsDiscovering && (DiscoveryError is not null || !HasDevices);
    public string DiscoveryHint => DiscoveryError ?? "暂未发现设备。请确认两端已登录同一小米账号并连接同一局域网。";

    public async Task RestoreAsync(CancellationToken token)
    {
        try
        {
            Destination = await Task.Run(() => receiveSettings.LoadReceiveFolderAsync(token), token) ?? Destination;
            CanUseReceiveFolder = true;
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
        var autoReceive = await Task.Run(() => receiveSettings.LoadAutoReceiveAsync(token), token);
        token.ThrowIfCancellationRequested();
        try
        {
            _session = new TransferSession(transport, Destination, confirm) { AutoReceive = autoReceive };
            AutoReceive = autoReceive;
            _catalog = new DeviceCatalog(cached);
            UpdateDeviceSelection();
            ReadSnapshot();
            _session.Changed += OnSessionChanged;
            IsDiscovering = true;
            _session.Start();
            IsSignedIn = true;
            Error = null;
            CanChangeAutoReceive = true;
            // 扫码框关闭会取消它的令牌，账号资料应跟随整个登录会话。
            _profileCancellation = new CancellationTokenSource();
            _profileWork = LoadProfileAsync(_profileCancellation.Token);
        }
        catch (Exception)
        {
            await StopSessionAsync();
            Error = "无法启动互传，请检查接收位置与网络连接后重新登录。";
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
            Devices = devices;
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

        OnPropertyChanged(nameof(DeviceTransfers));
        // 互传页保留最近两条和全部进行中的任务，进度变化只更新原有卡片。
        var recent = Transfers.Where((item, index) => index < 2 || item.IsActive).ToArray();
        if (!RecentTransfers.SequenceEqual(recent))
        {
            RecentTransfers = recent;
        }
    }

    private void UpdateDeviceCards(IReadOnlyList<TransferDevice> devices)
    {
        // 端点变化后新建会话。只有重新通过同账号认证的设备才能恢复自己的开关。
        var previous = DeviceCards.ToDictionary(card => card.Device.Id, StringComparer.Ordinal);
        var current = new List<DeviceViewModel>(devices.Count);
        foreach (var device in devices.DistinctBy(item => item.StableId, StringComparer.Ordinal))
        {
            if (previous.Remove(device.Id, out var card)) card.Device = device;
            else card = CreateDeviceCard(device);
            card.Sender.Target = device;
            current.Add(card);
        }
        _disconnecting.RemoveAll(item => item.Work.IsCompletedSuccessfully);
        foreach (var removed in previous.Values)
        {
            // 地址变化时新卡已绑定同一个发送清单，旧卡退出不能解除新连接。
            var sender = removed.Sender;
            if (sender.Target?.Id == removed.Device.Id)
            {
                sender.Target = null;
                if (!sender.HasFiles && !sender.IsSending) _senders.Remove(removed.Device.StableId);
            }
            removed.DisableRevokedNotifications();
            _disconnecting.Add((removed.Device.StableId, removed.DisposeAsync().AsTask()));
        }
        foreach (var added in current.Except(DeviceCards))
        {
            // 同一台手机换地址时，旧连接的退订必须先于新连接的订阅完成。
            var id = added.Device.StableId;
            var previousSession = Task.WhenAll(_disconnecting.Where(item => item.StableId == id).Select(item => item.Work));
            var remembered = DeviceChoices.FirstOrDefault(item => item.StableId == id);
            added.SetPreviousCameraSession(previousSession);
            added.RestoreClipboard(remembered, previousSession);
            added.RestoreNotifications(remembered, previousSession);
            added.RestoreLocalRing(remembered?.LocalRingEnabled == true, previousSession, _localRingAudio, RememberLocalRing);
        }
        DeviceCards = current;
    }

    private DeviceViewModel CreateDeviceCard(TransferDevice device)
    {
        if (!_senders.TryGetValue(device.StableId, out var sender))
        {
            var session = _session!;
            sender = new FileSendViewModel(session, message =>
            {
                if (_session == session) Error = message;
            });
            _senders.Add(device.StableId, sender);
        }
        return new DeviceViewModel(device, openDevice(device), sender, RememberClipboard, RememberNotifications,
            RememberClipboardFormats);
    }

    [RelayCommand(CanExecute = nameof(IsSignedIn))]
    private void Refresh()
    {
        IsDiscovering = true;
        DiscoveryError = null;
        _ = QueueDeviceSaveAsync();
        foreach (var card in DeviceCards)
        {
            card.RetryClipboard();
            card.RetryLocalRing();
        }
        CurrentDevice?.RetryNotifications();
        _ = RefreshPowerAsync(force: true);
        _session?.Refresh();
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
        CanChangeAutoReceive = false;
        AutoReceive = false;
        AccountNickname = string.Empty;
        AccountAvatar = null;
        IsSignedIn = false;
        UpdateDeviceCards([]);
        _senders.Clear();
        Devices = [];
        _catalog = new DeviceCatalog();
        UpdateDeviceSelection();
        try
        {
            await Task.WhenAll(session.DisposeAsync().AsTask(), cancelProfile, _profileWork, _autoReceiveWrite,
                SaveDevicesAsync(_cacheWrite), Task.WhenAll(_disconnecting.Select(item => item.Work)));
        }
        finally
        {
            _cacheWrite = Task.FromResult<PendingDeviceSave?>(null);
            _disconnecting.Clear();
            _profileWork = Task.CompletedTask;
            _autoReceiveWrite = Task.CompletedTask;
            _transfersById.Clear();
            Transfers.Clear();
            RecentTransfers = [];
        }
    }

    public async ValueTask DisposeAsync() => await StopSessionAsync();
}
