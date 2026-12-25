using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Dialogs;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.Graphics;
using Windows.Storage;
using Launcher = Windows.System.Launcher;

namespace OhMyHyperConnect;

public sealed partial class MainWindow : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private readonly TaskScheduler _ui = TaskScheduler.FromCurrentSynchronizationContext();
    private Task _accountWork = Task.CompletedTask;
    private bool _closing;

    public MainWindow(ITransferAccount account, IDeviceCache deviceCache, IReceiveSettingsStore receiveSettings,
        ITransferTransport transport, Func<TransferDevice, DeviceSession> openDevice, CloudBridge cloud)
    {
        var dispatcher = DispatcherQueue;
        var destination = UserDataPaths.GetDefault().Documents;
        ViewModel = new MainViewModel(account, deviceCache, receiveSettings, transport, openDevice, destination, ConfirmAsync,
            action => dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => action()));
        Title = "Oh My Hyper Connect";
        SystemBackdrop = new MicaBackdrop();
        var history = new TransferHistory(ViewModel, OpenFolder_Click);
        _refreshButton = DevicePicker.Refresh(ViewModel);
        _devices = new DevicesPage(ViewModel, history, Account_Click, ChooseFiles_Click, Device_Drop);
        _transfer = new TransferPage(ViewModel, history, Account_Click, ChooseFiles_Click, Device_Drop);
        _history = history.All();
        _cloudPage = CreateCloudPage(cloud);
        _settings = new SettingsPage(ViewModel, Account_Click, OpenFolder_Click, ChangeFolder_Click);
        _navigation = CreateNavigation();
        _root = BuildShell();
        _root.Loaded += Root_Loaded;
        Content = _root;
        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        _navigation.SelectedItem = _transferItem;
        AppWindow.Closing += AppWindow_Closing;
    }

    public MainViewModel ViewModel { get; }

    private async void Root_Loaded(object sender, RoutedEventArgs args)
    {
        _root.Loaded -= Root_Loaded;
        var scale = _root.XamlRoot.RasterizationScale;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(360 * scale);
            presenter.PreferredMinimumHeight = (int)(340 * scale);
        }
        int width = Math.Min((int)(1120 * scale), area.Width);
        int height = Math.Min((int)(760 * scale), area.Height);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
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
            if (!_closing && !navigated && _transfer.View.Visibility == Visibility.Visible && ViewModel.HasDeviceTitle)
                _navigation.SelectedItem = _devicesItem;
            await cloudRestore;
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
                    Content = "将结束投屏和剪贴板同步，取消进行中的传输，并清除本机登录信息和设备缓存。",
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

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, CancellationToken token)
    {
        // WinUI 同一窗口只允许一个对话框。排队时间也计入本次请求的确认时限。
        await _dialogGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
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
        if (_closing || sender is not Button { Tag: DeviceViewModel device } || !device.Sender.CanEditFiles) return;
        var sendImmediately = _devicesItem.IsSelected;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id)
            {
                Title = $"发送到 {device.DeviceName}",
                CommitButtonText = sendImmediately ? "发送" : "添加"
            };
            var files = await picker.PickMultipleFilesAsync().AsTask(_lifetime.Token);
            if (files is { Count: > 0 } && CanUseTarget(device))
                await device.Sender.SelectFilesAsync(files.Select(file => file.Path), sendImmediately, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            ViewModel.Error = "无法添加文件，请重新选择或拖放文件。";
        }
    }

    private bool CanUseTarget(DeviceViewModel device)
    {
        if (_closing || !ViewModel.IsSignedIn) return false;
        if (!ViewModel.DeviceCards.Contains(device))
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
            var paths = await ReadDropPathsAsync(args, _lifetime.Token);
            if (!CanUseTarget(device)) return;
            if (paths.Length == 0)
            {
                ViewModel.Error = "没有读到拖入的文件，请使用文件选择器重试。";
                return;
            }
            await device.Sender.SelectFilesAsync(paths, sendImmediately: true, _lifetime.Token);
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

    private static async Task<string[]> ReadDropPathsAsync(DragEventArgs args, CancellationToken token)
    {
        // 只在取路径时占用拖放会话，后续磁盘访问和发送无需让资源管理器等待。
        var deferral = args.GetDeferral();
        try
        {
            var items = await args.DataView.GetStorageItemsAsync().AsTask(token);
            return items.Select(item => item.IsOfType(StorageItemTypes.File) ? item.Path : string.Empty).ToArray();
        }
        finally
        {
            deferral.Complete();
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
        if (_closing) return;
        var destination = sender is Button { Tag: string path } ? path : ViewModel.Destination;
        try
        {
            var token = _lifetime.Token;
            await Task.Run(() => Directory.CreateDirectory(destination), token);
            var folder = await StorageFolder.GetFolderFromPathAsync(destination).AsTask(token);
            if (!await Launcher.LaunchFolderAsync(folder).AsTask(token))
            {
                ViewModel.Error = "无法打开接收目录，请在文件资源管理器中查看。";
            }
        }
        catch (OperationCanceledException) when (_closing)
        {
        }
        catch (Exception)
        {
            ViewModel.Error = "无法打开接收目录，请检查文件夹位置和访问权限。";
        }
    }

    private void Error_CloseButtonClick(InfoBar sender, object args) => ViewModel.Error = null;

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        if (_closing)
        {
            return;
        }

        _closing = true;
        _navigation.IsEnabled = false;
        var cancellation = _lifetime.CancelAsync();
        await Task.Yield();
        try
        {
            await cancellation;
            await Task.WhenAll(CloseCloudAsync(), CloseTransfersAsync());
            await _dialogGate.WaitAsync();
            _dialogGate.Release();
        }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceError("关闭窗口时无法正常结束会话。");
        }
        finally
        {
            AppWindow.Closing -= AppWindow_Closing;
            _lifetime.Dispose();
            Close();
        }
    }

    private async Task CloseTransfersAsync()
    {
        try { await _accountWork; }
        finally { await ViewModel.DisposeAsync(); }
    }
}
