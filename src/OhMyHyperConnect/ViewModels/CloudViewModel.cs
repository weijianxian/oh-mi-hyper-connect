using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

internal enum CloudOperation { Restore, SignIn, Connect, Open, Refresh, Disconnect, SignOut }

[WinRT.GeneratedBindableCustomProperty([
    nameof(StatusText), nameof(RootPath), nameof(IsSignedIn), nameof(IsConnected), nameof(NeedsFolder),
    nameof(ShowWebLink), nameof(ShowLocalActions), nameof(ShowOtherAccount), nameof(Description),
    nameof(PrimaryText), nameof(IsIdle), nameof(IsBusy), nameof(CanCancel), nameof(Error), nameof(HasError)
], [])]
public sealed partial class CloudViewModel : ObservableObject, IAsyncDisposable
{
    private readonly CloudBridge _bridge;
    private readonly CancellationToken _lifetime;
    private readonly Action<Action> _dispatch;
    private readonly Func<CancellationToken, Task> _showSignIn;
    private readonly Func<CancellationToken, Task<string?>> _chooseFolder;
    private readonly Func<CancellationToken, Task<bool>> _confirmSignOut;
    private Task _work = Task.CompletedTask;
    private CancellationTokenSource? _current;
    private CloudOperation _retry;
    private string? _retryFolder;
    private bool _closed;

    internal CloudViewModel(CloudBridge bridge, CancellationToken lifetime, Action<Action> dispatch,
        Func<CancellationToken, Task> showSignIn, Func<CancellationToken, Task<string?>> chooseFolder,
        Func<CancellationToken, Task<bool>> confirmSignOut)
    {
        _bridge = bridge;
        _lifetime = lifetime;
        _dispatch = dispatch;
        _showSignIn = showSignIn;
        _chooseFolder = chooseFolder;
        _confirmSignOut = confirmSignOut;
        Status = bridge.Status;
        bridge.AuthorizationExpired += OnAuthorizationExpired;
        bridge.ItemAccessChanged += OnItemAccessChanged;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedIn), nameof(IsConnected), nameof(NeedsFolder))]
    [NotifyPropertyChangedFor(nameof(ShowWebLink), nameof(ShowLocalActions), nameof(ShowOtherAccount))]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(PrimaryText), nameof(RootPath))]
    internal partial CloudBridgeStatus Status { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(Description), nameof(NeedsFolder))]
    [NotifyPropertyChangedFor(nameof(ShowWebLink), nameof(ShowLocalActions), nameof(ShowOtherAccount))]
    private partial bool IsRootProtected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(IsIdle), nameof(IsBusy), nameof(CanCancel))]
    internal partial CloudOperation? Operation { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error != null;
    public bool IsSignedIn => Status.IsSignedIn;
    public bool IsConnected => Status.IsConnected;
    public bool NeedsFolder => IsSignedIn && !IsConnected && !IsRootProtected;
    public bool ShowWebLink => IsRootProtected || IsConnected && Status.ProtectedCount > 0;
    public bool ShowLocalActions => !IsRootProtected || IsConnected;
    public bool ShowOtherAccount => IsRootProtected && !IsSignedIn;
    public string Description => IsRootProtected
        ? "请在小米云服务中查看云盘内容。"
        : "云盘以只读方式连接，打开文件时按需下载。";
    public string RootPath => Status.RootPath ?? string.Empty;
    public bool IsIdle => Operation == null && !_closed && !_lifetime.IsCancellationRequested;
    public bool IsBusy => Operation != null;
    public bool CanCancel => Operation is CloudOperation.Restore or CloudOperation.Connect or CloudOperation.Refresh;

    public string PrimaryText => !IsSignedIn ? "扫码登录" : IsConnected ? "打开小米云盘" : "选择文件夹并连接";

    public string StatusText => Operation switch
    {
        CloudOperation.Restore => "正在恢复云盘连接…",
        CloudOperation.SignIn => "正在登录小米云盘…",
        CloudOperation.Connect => "正在连接云盘…",
        CloudOperation.Open => "正在打开小米云盘…",
        CloudOperation.Refresh => "正在刷新文件列表…",
        CloudOperation.Disconnect => "正在断开云盘连接…",
        CloudOperation.SignOut => "正在退出云盘授权…",
        _ when IsRootProtected => "云盘根目录受保护",
        _ when IsConnected && Status.ProtectedCount > 0 =>
            $"已连接，{Status.ItemCount:N0} 项可用，{Status.ProtectedCount:N0} 项受保护",
        _ when IsConnected => $"已连接，共 {Status.ItemCount:N0} 项",
        _ when IsSignedIn => "已登录，尚未连接",
        _ => "小米云盘需单独登录"
    };

    private void OnItemAccessChanged() => _dispatch(() =>
    {
        if (!_closed && !_lifetime.IsCancellationRequested) Status = _bridge.Status;
    });

    private void OnAuthorizationExpired() => _dispatch(() =>
    {
        if (_closed || _lifetime.IsCancellationRequested) return;
        // 下载失败的通知可能晚于下一次登录，回到 UI 线程再取当前状态。
        Status = _bridge.Status;
        if (!IsSignedIn && Operation != CloudOperation.SignIn) RequireSignIn();
    });

    private void RequireSignIn()
    {
        IsRootProtected = false;
        _retryFolder = null;
        _retry = CloudOperation.SignIn;
        Error = "云盘授权已失效，请重新扫码登录。";
    }

    internal void DismissError()
    {
        Error = null;
        _retryFolder = null;
    }

    internal async Task SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken token)
    {
        try
        {
            await Task.Run(() => _bridge.SignInAsync(showQrCode, token), token);
            IsRootProtected = false;
        }
        catch (CloudEncryptionException error) when (!token.IsCancellationRequested)
        {
            // 弹窗就地处理扫码失败，关闭后云盘页也应保留网页版入口。
            IsRootProtected = !error.IsUnconfirmed;
            throw;
        }
    }

    internal Task RestoreAsync() => StartAsync(CloudOperation.Restore);

    internal Task PrimaryAsync() => StartAsync(!IsSignedIn ? CloudOperation.SignIn
        : IsConnected ? CloudOperation.Open : CloudOperation.Connect);

    internal Task RetryAsync() => HasError ? StartAsync(_retry, _retryFolder) : Task.CompletedTask;

    internal Task StartAsync(CloudOperation operation, string? retryFolder = null)
    {
        if (!IsIdle) return Task.CompletedTask;
        var current = _bridge.Status;
        if (IsSignedIn && !current.IsSignedIn)
        {
            Status = current;
            RequireSignIn();
            return Task.CompletedTask;
        }
        _work = RunAsync(operation, retryFolder);
        return _work;
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (CanCancel && _current != null) await Task.WhenAll(_current.CancelAsync(), _work);
    }

    private async Task RunAsync(CloudOperation operation, string? folder)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        var token = request.Token;
        _current = request;
        Operation = operation;
        DismissError();
        try
        {
            switch (operation)
            {
                case CloudOperation.Restore:
                    await Task.Run(() => _bridge.RestoreAsync(token), token);
                    IsRootProtected = false;
                    break;
                case CloudOperation.SignIn:
                    await _showSignIn(token);
                    break;
                case CloudOperation.Connect:
                    folder ??= await _chooseFolder(token);
                    if (folder != null)
                    {
                        await Task.Run(() => _bridge.ConnectAsync(folder, token), token);
                        IsRootProtected = false;
                    }
                    break;
                case CloudOperation.Open:
                    await _bridge.OpenFolderAsync(token);
                    break;
                case CloudOperation.Refresh:
                    await Task.Run(() => _bridge.RefreshAsync(token), token);
                    IsRootProtected = false;
                    break;
                case CloudOperation.Disconnect:
                    await Task.Run(() => _bridge.DisconnectAsync(token), token);
                    break;
                case CloudOperation.SignOut:
                    if (await _confirmSignOut(token))
                    {
                        await Task.Run(() => _bridge.SignOutAsync(token), token);
                        IsRootProtected = false;
                    }
                    break;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (CloudLoginRequiredException)
        {
            RequireSignIn();
        }
        catch (CloudEncryptionException error) when (!error.IsUnconfirmed)
        {
            IsRootProtected = true;
        }
        catch (Exception ex)
        {
            // 后台下载可能已经报告授权失效，避免用被中断的刷新结果覆盖重登提示。
            if (HasError) return;
            _retry = operation;
            _retryFolder = ex is ArgumentException or PathTooLongException or CloudFolderException ? null : folder;
            Error = FailureMessage(operation, ex);
        }
        finally
        {
            // 取消或失败前可能已完成授权或断开连接，以核心实际状态为准。
            Status = _bridge.Status;
            _current = null;
            Operation = null;
        }
    }

    private static string FailureMessage(CloudOperation operation, Exception error) => error switch
    {
        CloudEncryptionException or CloudFolderException => error.Message,
        TimeoutException or OperationCanceledException => "云盘请求超时，请重试。",
        HttpRequestException => "无法连接小米云盘，请检查网络后重试。",
        _ when operation == CloudOperation.Open => "无法打开小米云盘，请检查本地文件夹是否可用。",
        _ when operation == CloudOperation.SignOut => "退出云盘授权失败，请重试。",
        _ when operation == CloudOperation.Disconnect => "无法断开云盘，请关闭占用的文件后重试。",
        PathTooLongException => "云盘路径过长，请缩短文件夹路径后重试。",
        InvalidDataException => "云盘文件列表异常，请检查是否有 Windows 不支持的文件名。",
        ArgumentException when operation == CloudOperation.Connect => "请选择本机磁盘上的文件夹。",
        UnauthorizedAccessException => "无法访问云盘目录，请检查文件夹权限后重试。",
        _ when operation == CloudOperation.Restore => "无法恢复云盘连接，请重试或重新连接。",
        _ when operation == CloudOperation.SignIn => "无法打开登录窗口，请重试。",
        _ when operation == CloudOperation.Connect => "连接失败，请检查网络或重新选择本地文件夹。",
        _ => "刷新失败，请检查网络和本地云盘目录后重试。"
    };

    public async ValueTask DisposeAsync()
    {
        _closed = true;
        _bridge.AuthorizationExpired -= OnAuthorizationExpired;
        _bridge.ItemAccessChanged -= OnItemAccessChanged;
        try
        {
            await Task.WhenAll(_current?.CancelAsync() ?? Task.CompletedTask, _work);
        }
        finally
        {
            await Task.Run(async () => await _bridge.DisposeAsync());
        }
    }
}
