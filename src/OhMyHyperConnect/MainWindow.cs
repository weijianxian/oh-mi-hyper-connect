using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Devices;
using OhMyHyperConnect.Dialogs;
using OhMyHyperConnect.Diagnostics;
using OhMyHyperConnect.Shell;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.Storage;
using Launcher = Windows.System.Launcher;

namespace OhMyHyperConnect;

public sealed partial class MainWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private readonly TaskScheduler _ui = TaskScheduler.FromCurrentSynchronizationContext();
    private Task _accountWork = Task.CompletedTask;
    private NotificationPrivacySetting? _notificationPrivacy;
    private readonly DiagnosticsSetting _diagnostics;
    private readonly UpdateSetting _updates;
    private readonly DeviceNameSetting _deviceName;
    private readonly LanAdapterSetting _lanAdapter;
    private readonly WindowPlacement _placement;
    private readonly ExplorerHotkeySetting _explorerHotkey;
    private bool _closing;

    public MainWindow(ITransferAccount account, IDeviceCache deviceCache, IReceiveSettingsStore receiveSettings,
        ITransferTransport transport, Func<TransferDevice, DeviceSession> openDevice, CloudBridge cloud,
        IDeviceNameStore deviceNameStore, ILanAdapterStore lanAdapterStore, Action? showTestNotification = null)
    {
        var dispatcher = DispatcherQueue;
        var destination = UserDataPaths.GetDefault().Documents;
        ViewModel = new MainViewModel(account, deviceCache, receiveSettings, transport, openDevice, destination,
            ConfirmAsync, ConfirmScreenAsync, action => dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => action()));
        Title = "Oh My Hyper Connect";
        SystemBackdrop = new MicaBackdrop();
        var history = new TransferHistory(ViewModel, OpenFolder_Click, SendFromHistoryAsync,
            ShowDialogAsync, _lifetime.Token);
        _refreshButton = DevicePicker.Refresh(ViewModel);
        _devices = new DevicesPage(ViewModel, history, Account_Click, ChooseFiles_Click, Device_Drop, showTestNotification);
        _transfer = new TransferPage(ViewModel, history, Account_Click, ChooseFiles_Click, Device_Drop);
        _history = history.All(out _revealTransfer);
        _cloudPage = CreateCloudPage(cloud);
        _updates = new UpdateSetting(_lifetime.Token);
        _deviceName = new DeviceNameSetting(deviceNameStore, ShowDialogAsync, _lifetime.Token);
        _lanAdapter = new LanAdapterSetting(lanAdapterStore, _lifetime.Token);
        _settings = new SettingsPage(ViewModel, Account_Click, OpenFolder_Click, ChangeFolder_Click, _updates,
            _deviceName, _lanAdapter);
        _settings.ChangeLanState.Click += async (_, _) => await ChangeLanStateAsync(!ViewModel.IsLanPaused);
        InitializeExplorerMenu();
        _explorerHotkey = new ExplorerHotkeySetting(WinRT.Interop.WindowNative.GetWindowHandle(this),
            dispatcher, _lifetime.Token, ShowExplorerSelectionAsync);
        _settings.SystemSettings.Children.Add(_explorerHotkey.View);
        _diagnostics = new DiagnosticsSetting(ViewModel, AppWindow.Id, _lifetime.Token, _cloudPage.Model, _dialogGate);
        _settings.SystemSettings.Children.Add(_diagnostics.View);
        _navigation = CreateNavigation();
        _root = BuildShell();
        _placement = new WindowPlacement(this);
        Content = _root;
        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        _navigation.SelectedItem = _transferItem;
        AppWindow.Closing += AppWindow_Closing;
        InitializeDropPanel();
        InitializeTray();
        InitializeTaskbarProgress();
    }

    public MainViewModel ViewModel { get; }

    internal void AddNotificationPrivacy(NotificationPrivacySetting setting)
    {
        _notificationPrivacy = setting;
        _settings.SystemSettings.Children.Insert(0, setting.View);
    }

    internal async Task StartAsync(DesktopLaunch launch)
    {
        DiagnosticLog.Info("MainWindow",
            $"窗口启动：startup={launch.Startup}，待发送路径={_pendingPaths.Count}，浏览器接力={_explorerLaunchTimer != null}。");
        await _placement.LoadAsync(_lifetime.Token);
        if (_closing) return;
        if (!launch.Startup || _tray == null) ShowLaunch(launch);
        var shortcuts = InitializeShortcutsAsync();
        // 本地恢复期间用户可能已经点过导航项，不能再把他带回设备页。
        var navigated = false;
        void OnInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args) => navigated = true;
        _navigation.ItemInvoked += OnInvoked;
        try
        {
            // 云盘恢复可涉及远程目录枚举，互传登录和导航不必等待它。
            var cloudRestore = RestoreCloudAsync();
            _accountWork = ViewModel.RestoreAsync(_lifetime.Token);
            await _accountWork;
            if (!_closing && !navigated && _pendingPaths.Count == 0 && _explorerLaunchTimer == null &&
                _transfer.View.Visibility == Visibility.Visible && ViewModel.HasDeviceTitle)
                _navigation.SelectedItem = _devicesItem;
            await Task.WhenAll(cloudRestore, shortcuts);
        }
        finally
        {
            _navigation.ItemInvoked -= OnInvoked;
        }
    }

    private void Account_Click(object sender, RoutedEventArgs args)
    {
        if (!_closing && _accountWork.IsCompleted)
        {
            _accountWork = ChangeAccountAsync(signIn: !ViewModel.IsSignedIn);
        }
    }

    private async Task ChangeAccountAsync(bool signIn)
    {
        try
        {
            if (signIn)
            {
                var dialog = new SignInDialog(ViewModel, _lifetime.Token);
                try
                {
                    await ShowDialogAsync(dialog, _lifetime.Token);
                }
                finally
                {
                    await dialog.FinishAsync();
                }
            }
            else
            {
                var dialog = new ContentDialog
                {
                    Title = "退出小米账号？",
                    Content = "将结束投屏、剪贴板互通和通知同步，取消进行中的传输，并清除本机登录信息和设备缓存。",
                    PrimaryButtonText = "退出登录",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await ShowDialogAsync(dialog, _lifetime.Token) == ContentDialogResult.Primary)
                {
                    await ViewModel.SignOutAsync();
                }
            }

            if (!_closing && signIn == ViewModel.IsSignedIn)
            {
                var target = signIn ? _refreshButton : _transfer.SignInButton;
                if (_settingsItem.IsSelected) target = signIn ? _settings.SignOutButton : _settings.SignInButton;
                if (_devicesItem.IsSelected) target = signIn ? _refreshButton : _devices.SignInButton;
                target.Focus(FocusState.Programmatic);
            }
        }
        catch (OperationCanceledException) when (_closing)
        {
        }
        catch (Exception)
        {
            ViewModel.Error = "无法更新登录状态，请重试。";
        }
    }

    private Task<bool> ConfirmAsync(TransferSnapshot offer, CancellationToken token) =>
        Task.Factory.StartNew(() => ConfirmOnUiAsync(offer, token), token,
            TaskCreationOptions.DenyChildAttach, _ui).Unwrap();

    private async Task<bool> ConfirmOnUiAsync(TransferSnapshot offer, CancellationToken token)
    {
        if (_closing || token.IsCancellationRequested)
        {
            return false;
        }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        try
        {
            if (!AppWindow.IsVisible) BringToFront();
            var dialog = new ReceiveDialog(offer);
            var result = await ShowDialogAsync(dialog, request.Token);
            return !_closing && result == ContentDialogResult.Primary && !request.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception)
        {
            ViewModel.Error = "无法显示接收请求，请让对方重新发送。";
            return false;
        }
    }

    private async Task<bool> ConfirmScreenAsync(DeviceViewModel card, ScreenInvitation invitation, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        try
        {
            return await Task.Factory.StartNew(ShowAsync, request.Token, TaskCreationOptions.DenyChildAttach, _ui)
                .Unwrap().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error)
        {
            DiagnosticLog.Exception("Screen", "无法处理手机投屏请求", error);
            return false;
        }

        async Task<bool> ShowAsync()
        {
            var requester = card.Device;
            bool CanAccept() => !_closing && !request.IsCancellationRequested &&
                ViewModel.CanAcceptScreen(card, requester);

            if (!CanAccept()) return false;
            if (!AppWindow.IsVisible ||
                AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
                BringToFront();
            var dialog = new ContentDialog
            {
                Title = invitation.IsConnectionRequest ? "开启整屏投屏？" : "接受手机投屏？",
                Content = invitation.IsConnectionRequest
                    ? $"“{requester.Name}”请求建立互联连接。开启投屏后，你可以在这台电脑上查看和控制手机的整个屏幕。"
                    : $"“{requester.Name}”请求共享手机屏幕。接受后，你可以在这台电脑上查看和控制这部手机。",
                PrimaryButtonText = invitation.IsConnectionRequest ? "开启投屏" : "接受",
                CloseButtonText = "拒绝",
                DefaultButton = ContentDialogButton.Close
            };
            var result = await ShowDialogAsync(dialog, request.Token);
            return result == ContentDialogResult.Primary && CanAccept() &&
                ScreenWindow.TryOpen(ViewModel, card, invitation, request.Token);
        }
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, CancellationToken token)
    {
        // WinUI 同一窗口只允许一个对话框。排队时间也计入本次请求的确认时限。
        await _dialogGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            // 独立的发送窗口占用互斥期间，主窗口可能已经收进托盘。
            if (!AppWindow.IsVisible) BringToFront();
            dialog.XamlRoot = _root.XamlRoot;
            var dispatcher = DispatcherQueue;
            using var cancellation = token.Register(() => dispatcher.TryEnqueue(() => dialog.Hide()));
            var result = await dialog.ShowAsync();
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    private async void ChooseFiles_Click(object sender, RoutedEventArgs args)
    {
        if (_closing || sender is not FrameworkElement control) return;
        var request = control.Tag as FileSendRequest;
        var device = request?.Device ?? control.Tag as DeviceViewModel;
        if (device == null || !CanUseTarget(device)) return;
        try
        {
            if (request?.Action == FileSendAction.ChooseRecipients)
            {
                await ChooseRecipientsAsync(device, null, _lifetime.Token);
                return;
            }
            var sendImmediately = _devicesItem.IsSelected && request?.Action != FileSendAction.Paste;
            await device.Sender.SelectFilesAsync(
                ct => request?.Action == FileSendAction.Paste
                    ? PasteFilePathsAsync(ct)
                    : PickSendPathsAsync(device, request?.Action == FileSendAction.Folder, sendImmediately, ct),
                sendImmediately, (batch, ct) => PreviewSendAsync(device, batch, ct), _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            ViewModel.Error = request?.Action == FileSendAction.Paste
                ? "无法读取剪贴板中的文件，请重新复制或使用文件选择器。"
                : "无法选择文件或设备，请重试。";
        }
    }

    private bool CanUseTarget(DeviceViewModel device)
    {
        if (_closing || !ViewModel.IsSignedIn) return false;
        if (!ViewModel.DeviceCards.Contains(device) || !device.Device.IsSameConnection(device.Sender.Target))
        {
            ViewModel.Error = "目标设备已断开，请重新选择。";
            return false;
        }
        if (device.Sender.CanEditFiles) return true;
        ViewModel.Error = "这台设备正在处理其他文件，请稍后重试。";
        return false;
    }

    private async void Device_Drop(DeviceViewModel device, DragEventArgs args)
    {
        if (!CanUseTarget(device)) return;
        try
        {
            await device.Sender.SelectFilesAsync(ct => FileDropTarget.ReadPathsAsync(args, ct), sendImmediately: true,
                (batch, ct) => PreviewSendAsync(device, batch, ct), _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (UnauthorizedAccessException)
        {
            ViewModel.Error = "无法访问拖入的文件，请检查文件权限或使用文件选择器。";
        }
        catch (Exception)
        {
            ViewModel.Error = "无法读取拖放的文件，请使用文件选择器重试。";
        }
    }

    private async void ChangeFolder_Click(object sender, RoutedEventArgs args)
    {
        if (_closing || !ViewModel.CanUseReceiveFolder || !_dialogGate.Wait(0)) return;
        try
        {
            var token = _lifetime.Token;
            var picker = new FolderPicker(AppWindow.Id)
            {
                Title = "选择文件互传接收位置",
                CommitButtonText = "选择文件夹"
            };
            var folder = await picker.PickSingleFolderAsync().AsTask(token);
            if (folder != null) await ViewModel.ChangeReceiveFolderAsync(folder.Path, token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            ViewModel.Error = MainViewModel.ReceiveFolderError;
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: TransferItemViewModel item })
        {
            var record = new TransferHistory.Record(ViewModel, item);
            if (item.Received && record.IsCurrent && item.Destination is { } path && Path.IsPathFullyQualified(path))
                await OpenDestinationAsync(path, record);
            return;
        }
        await OpenDestinationAsync(ViewModel.Destination);
    }

    private async Task OpenDestinationAsync(string destination, TransferHistory.Record? record = null)
    {
        if (_closing) return;
        try
        {
            var token = _lifetime.Token;
            if (record == null) await Task.Run(() => Directory.CreateDirectory(destination), token);
            var folder = await StorageFolder.GetFolderFromPathAsync(destination).AsTask(token);
            if (_closing || record is { IsCurrent: false }) return;
            if (!await Launcher.LaunchFolderAsync(folder).AsTask(token) && !_closing && record is not { IsCurrent: false })
            {
                ViewModel.Error = "无法打开接收目录，请在文件资源管理器中查看。";
            }
        }
        catch (OperationCanceledException) when (_closing)
        {
        }
        catch (Exception)
        {
            if (_closing || record is { IsCurrent: false }) return;
            if (!AppWindow.IsVisible) BringToFront();
            ViewModel.Error = "无法打开接收目录，请检查文件夹位置和访问权限。";
        }
    }

    private void Error_CloseButtonClick(InfoBar sender, object args) => ViewModel.Error = null;

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        DiagnosticLog.Info("MainWindow", "收到窗口关闭请求。");
        args.Cancel = true;
        if (_closing) return;
        if (_tray != null)
        {
            if (_dialogGate.CurrentCount != 0 || _recipientWindow != null) _placement.Hide();
            return;
        }
        await ExitAsync();
    }

    private async Task ExitAsync()
    {
        if (_closing) return;
        DiagnosticLog.Info("MainWindow", "开始退出应用。");
        _closing = true;
        _explorerHotkey.Dispose();
        CloseTaskbarProgress();
        _tray?.Dispose();
        _tray = null;
        _navigation.IsEnabled = false;
        var cancellation = Task.WhenAll(_lifetime.CancelAsync(), _placement.CloseAsync(),
            CloseTransferNotificationsAsync(), CloseDropPanelAsync());
        await Task.Yield();
        try
        {
            await cancellation;
            await Task.WhenAll(CloseCloudAsync(), CloseTransfersAsync(), _saveTray, _saveShortcut,
                _notificationPrivacy?.PendingSave ?? Task.CompletedTask, _diagnostics.PendingSave, _updates.PendingCheck,
                _deviceName.Pending, _lanAdapter.Pending, _explorerHotkey.Pending, CloseExplorerMenuAsync());
            await _dialogGate.WaitAsync();
            _dialogGate.Release();
        }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceError("关闭窗口时无法正常结束会话。");
            DiagnosticLog.Warning("MainWindow", "关闭窗口时无法正常结束会话。");
        }
        finally
        {
            AppWindow.Closing -= AppWindow_Closing;
            _lifetime.Dispose();
            Close();
            DiagnosticLog.Info("MainWindow", "应用退出流程完成。");
        }
    }

    private async Task CloseTransfersAsync()
    {
        try { await _accountWork; }
        finally { await ViewModel.DisposeAsync(); }
    }
}
