using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Devices;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

// WinUI 绑定只访问展示属性。命令由 MVVM Toolkit 生成，直接传给控件。
[WinRT.GeneratedBindableCustomProperty([
    nameof(AccountNickname), nameof(AccountAvatar), nameof(AccountDisplayName), nameof(AccountButtonName),
    nameof(AccountStatus), nameof(ShowAccountStatus), nameof(IsChangingAccount), nameof(IsSignedIn), nameof(IsSignedOut),
    nameof(Destination), nameof(CanUseReceiveFolder), nameof(AutoReceive), nameof(CanChangeAutoReceive),
    nameof(SeparateReceiveFolders), nameof(CanChangeSeparateReceiveFolders),
    nameof(IsLanPaused), nameof(IsChangingLanState), nameof(CanChangeLanState), nameof(CanRefreshDevices),
    nameof(LanAction), nameof(LanStatus),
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
    Func<DeviceViewModel, ScreenInvitation, CancellationToken, Task<bool>> confirmScreen,
    Action<Action> dispatch) : ObservableObject, IAsyncDisposable
{
    private readonly Dictionary<Guid, TransferItemViewModel> _transfersById = [];
    private readonly Dictionary<string, FileSendViewModel> _senders = new(StringComparer.Ordinal);
    internal FileSendHistory SendHistory { get; } = new();
    private readonly List<(string StableId, Task Work)> _disconnecting = [];
    private readonly LocalRingAudio _localRingAudio = new();
    private TransferSession? _session;
    private CancellationTokenSource? _profileCancellation;
    private Task _profileWork = Task.CompletedTask;
    private int _updateQueued;
    private string? _lastDiscoveryError;

    public ObservableCollection<TransferItemViewModel> Transfers { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTransfers), nameof(HasNoTransfers))]
    public partial IReadOnlyList<TransferItemViewModel> RecentTransfers { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedOut), nameof(AccountStatus), nameof(ShowAccountStatus))]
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
    public string DiscoveryHint => LanStatus ?? DiscoveryError ??
        "暂未发现设备。请确认两端已登录同一小米账号并连接同一局域网。";

    public async Task RestoreAsync(CancellationToken token)
    {
        DiagnosticLog.Info("Account", "开始恢复登录。");
        try
        {
            await RestoreReceiveSettingsAsync(token);
            if (await Task.Run(() => account.RestoreAsync(token), token))
            {
                token.ThrowIfCancellationRequested();
                await StartSessionAsync(token);
            }
            else
            {
                DiagnosticLog.Info("Account", "没有可恢复的登录。");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            DiagnosticLog.Info("Account", "恢复登录已取消。");
        }
        catch (Exception error)
        {
            DiagnosticLog.Exception("Account", "恢复登录失败", error);
            Error = "无法恢复登录，请重新扫码。";
        }
        finally
        {
            IsChangingAccount = false;
        }
    }

    public async Task SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken token)
    {
        DiagnosticLog.Info("Account", "开始扫码登录。");
        await Task.Run(() => account.SignInAsync(showQrCode, token), token);
        token.ThrowIfCancellationRequested();
        await StartSessionAsync(token);
        DiagnosticLog.Info("Account", "扫码登录会话已启动。");
    }

    private async Task StartSessionAsync(CancellationToken token)
    {
        DiagnosticLog.Info("Session", "开始启动互传会话。");
        var cached = await LoadDevicesAsync(token);
        var autoReceive = await Task.Run(() => receiveSettings.LoadAutoReceiveAsync(token), token);
        token.ThrowIfCancellationRequested();
        try
        {
            _session = CreateTransferSession(autoReceive);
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
            DiagnosticLog.Info("Session",
                $"互传会话已启动：缓存设备 {cached?.Devices.Count ?? 0} 台，自动接收={autoReceive}。");
            // 扫码框关闭会取消它的令牌，账号资料应跟随整个登录会话。
            _profileCancellation = new CancellationTokenSource();
            _profileWork = LoadProfileAsync(_profileCancellation.Token);
        }
        catch (Exception error)
        {
            DiagnosticLog.Exception("Session", "启动互传会话失败", error);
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
            DiagnosticLog.Warning("Account", "未能加载完整的小米账号资料。");
        }
    }

    public async Task SignOutAsync()
    {
        DiagnosticLog.Info("Account", "开始退出登录。");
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
            DiagnosticLog.Info("Account", "退出登录完成。");
        }
        catch (Exception error)
        {
            DiagnosticLog.Exception("Account", "退出登录失败", error);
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
        if (DiscoveryError is not null && DiscoveryError != _lastDiscoveryError)
            DiagnosticLog.Warning("Discovery", "设备发现失败。");
        _lastDiscoveryError = DiscoveryError;
        var devices = _session.Devices;
        // 断线和重连通知可能合并。会话仅在名称、身份或连接代次变化时替换设备对象。
        if (!Devices.SequenceEqual(devices, ReferenceEqualityComparer.Instance))
        {
            DiagnosticLog.Info("Discovery", $"已认证设备 {devices.Count} 台。");
            Devices = devices;
            UpdateDeviceCards(devices);
            UpdateDeviceSelection();
        }

        // 会话按创建顺序追加任务，手动移除终态记录时同步更新索引。
        var recentChanged = false;
        foreach (var snapshot in _session.Transfers)
        {
            if (_transfersById.TryGetValue(snapshot.Id, out var item))
            {
                if (!item.IsActive)
                {
                    continue;
                }
                var previousPhase = item.Phase;
                var previousBytes = item.Progress.BytesTransferred;
                item.Update(snapshot);
                if (previousPhase != snapshot.Progress.Phase)
                    DiagnosticLog.Info("Transfer",
                        $"{snapshot.Direction} {snapshot.Progress.Phase}：{snapshot.Files.Count} 个文件，" +
                        $"{snapshot.Progress.BytesTransferred}/{snapshot.Progress.TotalBytes} 字节。");
                else if (snapshot.Progress.Phase == TransferPhase.Transferring &&
                    snapshot.Progress.BytesTransferred - previousBytes >= 8L * 1024 * 1024)
                    DiagnosticLog.Info("Transfer",
                        $"{snapshot.Direction} 进度：" +
                        $"{snapshot.Progress.BytesTransferred}/{snapshot.Progress.TotalBytes} 字节。");
                recentChanged |= !item.IsActive;
            }
            else
            {
                item = new TransferItemViewModel(snapshot, id => _session?.Cancel(id));
                DiagnosticLog.Info("Transfer",
                    $"新任务：{snapshot.Direction}，" +
                    $"{snapshot.Files.Count} 个文件，{snapshot.Progress.TotalBytes} 字节。");
                _transfersById.Add(snapshot.Id, item);
                Transfers.Insert(0, item);
                recentChanged = true;
            }
        }

        if (!recentChanged)
        {
            return;
        }

        UpdateTransferSummaries();
    }

    private void UpdateDeviceCards(IReadOnlyList<TransferDevice> devices)
    {
        // 同一稳定身份可复用待发列表，只有同一次在线连接才能复用设备卡。
        var previous = DeviceCards.ToDictionary(card => card.Device.StableId, StringComparer.Ordinal);
        var current = new List<DeviceViewModel>(devices.Count);
        foreach (var device in devices.DistinctBy(item => item.StableId, StringComparer.Ordinal))
        {
            if (previous.TryGetValue(device.StableId, out var card) && card.Device.IsSameConnection(device))
            {
                previous.Remove(device.StableId);
                card.Device = device;
            }
            else card = CreateDeviceCard(device);
            card.Sender.Target = device;
            current.Add(card);
        }
        _disconnecting.RemoveAll(item => item.Work.IsCompletedSuccessfully);
        foreach (var removed in previous.Values)
        {
            DiagnosticLog.Info("Device", "设备离线。");
            // 同址重连时新卡也可能已绑定同一个发送清单，旧卡退出不能解除新连接。
            var sender = removed.Sender;
            if (removed.Device.IsSameConnection(sender.Target))
            {
                sender.Target = null;
                if (!sender.HasFiles && !sender.IsSending) _senders.Remove(removed.Device.StableId);
            }
            removed.DisableRevokedNotifications();
            _disconnecting.Add((removed.Device.StableId, removed.DisposeAsync().AsTask()));
        }
        foreach (var added in current.Except(DeviceCards))
        {
            DiagnosticLog.Info("Device", "设备已认证。");
            // 同一台手机换地址时，旧连接的退订必须先于新连接的订阅完成。
            var id = added.Device.StableId;
            var previousSession = Task.WhenAll(_disconnecting.Where(item => item.StableId == id).Select(item => item.Work));
            var remembered = DeviceChoices.FirstOrDefault(item => item.StableId == id);
            added.SetPreviousCameraSession(previousSession);
            added.ListenForScreen(previousSession, (invitation, token) => confirmScreen(added, invitation, token));
            added.RestoreClipboard(remembered, previousSession);
            added.RestoreNotifications(remembered, previousSession);
            added.RestoreLocalRing(remembered?.LocalRingEnabled == true, previousSession, _localRingAudio, RememberLocalRing);
        }
        DeviceCards = current;
    }

    // 断线通知可能仍在 UI 队列中，接受前同时核对原设备卡和会话最新的在线连接。
    internal bool CanAcceptScreen(DeviceViewModel card, TransferDevice requester) =>
        HasLanSession && !IsChangingLanState && _session is { IsPaused: false } session &&
        card.CanStartScreen && DeviceCards.Contains(card) && requester.IsSameConnection(card.Device) &&
        session.Devices.Any(requester.IsSameConnection);

    private DeviceViewModel CreateDeviceCard(TransferDevice device)
    {
        if (!_senders.TryGetValue(device.StableId, out var sender))
        {
            var session = _session!;
            sender = new FileSendViewModel(session, message =>
            {
                if (_session == session) Error = message;
            }) { History = SendHistory };
            _senders.Add(device.StableId, sender);
        }
        return new DeviceViewModel(device, openDevice(device), sender, RememberClipboard, RememberNotifications,
            RememberClipboardFormats);
    }

    [RelayCommand(CanExecute = nameof(CanRefreshDevices))]
    private void Refresh()
    {
        if (!CanRefreshDevices) return;
        DiagnosticLog.Info("Discovery", "用户手动刷新设备。");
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
        DiagnosticLog.Info("Session", "开始停止互传会话。");
        if (_session is not { } session)
        {
            DiagnosticLog.Info("Session", "没有运行中的互传会话。");
            return;
        }

        session.Changed -= OnSessionChanged;
        _session = null;
        SendHistory.Clear();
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
            await Task.WhenAll(session.DisposeAsync().AsTask(), PendingLanChange, cancelProfile, _profileWork, _autoReceiveWrite,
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
            DiagnosticLog.Info("Session", "互传会话已停止。");
        }
    }

    public async ValueTask DisposeAsync() => await Task.WhenAll(CloseReceiveSettingsAsync(), StopSessionAsync());
}
