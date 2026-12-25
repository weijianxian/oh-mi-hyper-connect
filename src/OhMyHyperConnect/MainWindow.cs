using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Dialogs;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.ApplicationModel.DataTransfer;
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
    private bool? _dragContainsFiles;
    private bool _dropHighlighted;
    private bool _closing;

    public MainWindow(ITransferAccount account, IDeviceCache deviceCache, ITransferTransport transport,
        Func<TransferDevice, DeviceSession> openDevice)
    {
        var dispatcher = DispatcherQueue;
        var destination = UserDataPaths.GetDefault().Downloads;
        ViewModel = new MainViewModel(account, deviceCache, transport, openDevice, destination, ConfirmAsync,
            action => dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => action()));
        Title = "Oh My Hyper Connect";
        SystemBackdrop = new MicaBackdrop();
        var history = new TransferHistory(ViewModel, OpenFolder_Click);
        _devices = new DevicesPage(ViewModel, Account_Click, SendToDevice);
        _transfer = new TransferPage(ViewModel, history, Account_Click, ChooseFiles_Click, ShowHistory_Click);
        _history = history.All();
        _settings = new SettingsPage(ViewModel, Account_Click, OpenFolder_Click);
        _navigation = CreateNavigation();
        _root = BuildShell();
        _root.Loaded += Root_Loaded;
        _root.DragOver += Root_DragOver;
        _root.DragLeave += Root_DragLeave;
        _root.Drop += Root_Drop;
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
            _accountWork = ViewModel.RestoreAsync(_lifetime.Token);
            await _accountWork;
            if (!_closing && !navigated && _transferItem.IsSelected && ViewModel.HasDeviceTitle)
                _navigation.SelectedItem = _devicesItem;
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
                var target = signIn ? _transfer.RefreshButton : _transfer.SignInButton;
                if (_settingsItem.IsSelected) target = signIn ? _settings.SignOutButton : _settings.SignInButton;
                if (_devicesItem.IsSelected) target = signIn ? _devices.RefreshButton : _devices.SignInButton;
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
            var dialog = new ReceiveDialog(offer, offer.Destination ?? ViewModel.Destination);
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
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            var files = await picker.PickMultipleFilesAsync().AsTask(_lifetime.Token);
            if (files is { Count: > 0 } && !_closing)
            {
                await ViewModel.AddFilesAsync(files.Select(file => file.Path), _lifetime.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            ViewModel.Error = "无法添加文件，请重新选择或拖放文件。";
        }
    }

    private void Root_DragOver(object sender, DragEventArgs args)
    {
        // 拖动期间数据格式固定，窗口是否允许添加文件则可能变化。
        _dragContainsFiles ??= args.DataView.Contains(StandardDataFormats.StorageItems);
        bool allowed = _dragContainsFiles.Value && !_closing && ViewModel.CanEditFiles;
        args.AcceptedOperation = allowed ? DataPackageOperation.Copy : DataPackageOperation.None;
        args.Handled = true;
        if (allowed == _dropHighlighted)
        {
            return;
        }

        _dropHighlighted = allowed;
        _transfer.DropOutline.Opacity = allowed ? 1 : 0;
        if (allowed && args.DragUIOverride is { } preview)
        {
            preview.Caption = "添加到待发送文件";
        }
    }

    private void Root_DragLeave(object sender, DragEventArgs args) => ClearDropFeedback();

    private void ClearDropFeedback()
    {
        _dragContainsFiles = null;
        _dropHighlighted = false;
        _transfer.DropOutline.Opacity = 0;
    }

    private async void Root_Drop(object sender, DragEventArgs args)
    {
        ClearDropFeedback();
        args.Handled = true;
        if (_closing || !ViewModel.CanEditFiles || !args.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        try
        {
            var paths = await ReadDropPathsAsync(args, _lifetime.Token);
            if (_closing || !ViewModel.CanEditFiles)
            {
                return;
            }
            if (paths.Length == 0)
            {
                ViewModel.Error = "没有读到拖入的文件，请使用“添加文件”重新选择。";
                return;
            }
            var previousCount = ViewModel.Files.Count;
            await ViewModel.AddFilesAsync(paths, _lifetime.Token);
            if (!_closing && ViewModel.Files.Count > previousCount && !_transferItem.IsSelected)
            {
                NavigateTo(_transferItem, _transfer.ChooseFilesButton);
            }
        }
        catch (OperationCanceledException) when (_closing)
        {
        }
        catch (UnauthorizedAccessException)
        {
            ViewModel.Error = "无法访问拖入的文件，请检查文件权限或使用“添加文件”。";
        }
        catch (Exception)
        {
            ViewModel.Error = "无法读取拖放的文件，请使用“添加文件”重新选择。";
        }
    }

    private static async Task<string[]> ReadDropPathsAsync(DragEventArgs args, CancellationToken token)
    {
        // 只在取路径时占用拖放会话，后续磁盘访问和导航无需让资源管理器等待。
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

    private async void OpenFolder_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            var token = _lifetime.Token;
            await Task.Run(() => Directory.CreateDirectory(ViewModel.Destination), token);
            var folder = await StorageFolder.GetFolderFromPathAsync(ViewModel.Destination).AsTask(token);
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
            ViewModel.Error = "无法打开接收目录，请检查下载文件夹的访问权限。";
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
            await _accountWork;
            await ViewModel.DisposeAsync();
            await _dialogGate.WaitAsync();
            _dialogGate.Release();
        }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceError("关闭窗口时无法正常结束互传会话。");
        }
        finally
        {
            AppWindow.Closing -= AppWindow_Closing;
            _lifetime.Dispose();
            Close();
        }
    }
}
