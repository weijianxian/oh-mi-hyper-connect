using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

internal enum CloudOperation { Restore, SignIn, Connect, RecheckRoot, Open, Refresh, Disconnect, SignOut, SaveFile }

[WinRT.GeneratedBindableCustomProperty([
    nameof(StatusText), nameof(RootPath), nameof(IsSignedIn), nameof(IsConnected), nameof(NeedsFolder),
    nameof(ShowWebLink), nameof(ShowLocalActions), nameof(ShowOtherAccount), nameof(Description),
    nameof(PrimaryText), nameof(IsIdle), nameof(IsBusy), nameof(CanCancel), nameof(Error), nameof(HasError),
    nameof(ShowQuota), nameof(QuotaText), nameof(HasQuota), nameof(QuotaPercent), nameof(ReadingQuota),
    nameof(CanReadQuota), nameof(ShowFiles), nameof(FileMessage), nameof(ReadingFiles), nameof(CanGoUp),
    nameof(CanSaveFile), nameof(FileSaveMessage), nameof(HasFileSaveMessage), nameof(HasSavedFile)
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
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(PrimaryText), nameof(RootPath), nameof(Description))]
    internal partial CloudBridgeStatus Status { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(IsIdle), nameof(IsBusy), nameof(CanCancel), nameof(CanReadQuota))]
    [NotifyPropertyChangedFor(nameof(CanSaveFile), nameof(CanGoUp))]
    internal partial CloudOperation? Operation { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error != null;
    internal CloudLibrary? Library => IsSignedIn ? _bridge.Library : null;
    public bool IsSignedIn => Status.IsSignedIn;
    public bool IsConnected => Status.IsConnected;
    public bool NeedsFolder => PrimaryOperation == CloudOperation.Connect;
    public bool ShowWebLink => Status.IsRootProtected || IsConnected && Status.ProtectedCount > 0;
    public bool ShowLocalActions => !Status.IsRootProtected || IsSignedIn;
    public bool ShowOtherAccount => Status.IsRootProtected && !IsSignedIn;
    public string Description => Status.IsRootProtected
        ? "请在小米云服务网页版查看云盘内容。"
        : "云盘以只读方式连接，打开文件时按需下载。";
    public string RootPath => Status.RootPath ?? string.Empty;
    public bool IsIdle => Operation == null && !_closed && !_lifetime.IsCancellationRequested;
    public bool IsBusy => Operation != null;
    public bool CanCancel => Operation is CloudOperation.Restore or CloudOperation.Connect
        or CloudOperation.RecheckRoot or CloudOperation.Refresh or CloudOperation.SaveFile;

    private CloudOperation PrimaryOperation => Status switch
    {
        { IsSignedIn: false } => CloudOperation.SignIn,
        { IsConnected: true } => CloudOperation.Open,
        { IsRootProtected: true } => CloudOperation.RecheckRoot,
        _ => CloudOperation.Connect
    };

    public string PrimaryText => PrimaryOperation switch
    {
        CloudOperation.SignIn => "扫码登录",
        CloudOperation.Open => "打开小米云盘",
        CloudOperation.RecheckRoot => "重新检查",
        _ => "选择文件夹并连接"
    };

    public string StatusText => Operation switch
    {
        CloudOperation.Restore => "正在恢复云盘连接…",
        CloudOperation.SignIn => "正在登录小米云服务…",
        CloudOperation.Connect => "正在连接云盘…",
        CloudOperation.RecheckRoot => "正在重新检查云盘访问权限…",
        CloudOperation.Open => "正在打开小米云盘…",
        CloudOperation.SaveFile => "正在另存云盘文件…",
        CloudOperation.Refresh => "正在刷新文件列表…",
        CloudOperation.Disconnect => "正在断开云盘连接…",
        CloudOperation.SignOut => "正在退出小米云服务…",
        _ when Status.IsRootProtected => "云盘根目录受保护",
        _ when IsConnected && !_bridge.HasSnapshot => "已连接，请刷新文件列表",
        _ when IsConnected && Status.ProtectedCount > 0 =>
            $"已连接，{Status.ItemCount:N0} 项可用，{Status.ProtectedCount:N0} 项受保护",
        _ when IsConnected => $"已连接，共 {Status.ItemCount:N0} 项",
        _ when IsSignedIn => "已登录，尚未连接",
        _ => "小米云服务需单独登录"
    };

    private void OnItemAccessChanged() => _dispatch(() =>
    {
        if (_closed || _lifetime.IsCancellationRequested) return;
        Status = _bridge.Status;
        UpdateDrive(accessChanged: true);
    });

    private void OnAuthorizationExpired() => _dispatch(() =>
    {
        if (_closed || _lifetime.IsCancellationRequested) return;
        // 下载失败的通知可能晚于下一次登录，回到 UI 线程再取当前状态。
        Status = _bridge.Status;
        UpdateDrive();
        if (!IsSignedIn && Operation != CloudOperation.SignIn) RequireSignIn();
    });

    private void RequireSignIn()
    {
        _retryFolder = null;
        _retry = CloudOperation.SignIn;
        Error = "小米云服务授权已失效，请重新扫码登录。";
    }

    internal void DismissError()
    {
        Error = null;
        _retryFolder = null;
    }

    internal Task SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken token) =>
        Task.Run(() => _bridge.SignInAsync(showQrCode, token), token);

    internal Task RestoreAsync() => StartAsync(CloudOperation.Restore);

    internal Task PrimaryAsync() => StartAsync(PrimaryOperation);

    internal Task RetryAsync() => HasError ? StartAsync(_retry, _retryFolder) : Task.CompletedTask;

    internal Task StartAsync(CloudOperation operation, string? retryFolder = null)
    {
        if (!IsIdle) return Task.CompletedTask;
        var current = _bridge.Status;
        if (IsSignedIn && !current.IsSignedIn)
        {
            Status = current;
            UpdateDrive();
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

    private async Task RunAsync(CloudOperation operation, string? folder,
        (CloudFileListing Listing, CloudEntry Entry)? save = null)
    {
        DiagnosticLog.Info("Cloud", $"开始云盘操作：{operation}。");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        var token = request.Token;
        _current = request;
        Operation = operation;
        PauseDrive(operation);
        DismissError();
        try
        {
            switch (operation)
            {
                case CloudOperation.Restore:
                    await Task.Run(() => _bridge.RestoreAsync(token), token);
                    break;
                case CloudOperation.SignIn:
                    await _showSignIn(token);
                    break;
                case CloudOperation.Connect:
                    folder ??= await _chooseFolder(token);
                    if (folder != null)
                        await Task.Run(() => _bridge.ConnectAsync(folder, token), token);
                    break;
                case CloudOperation.RecheckRoot:
                    await Task.Run(() => _bridge.RecheckRootAsync(token), token);
                    break;
                case CloudOperation.Open:
                    await _bridge.OpenFolderAsync(token);
                    break;
                case CloudOperation.SaveFile when save is { } file:
                    await SaveFileCoreAsync(file.Listing, file.Entry, token);
                    break;
                case CloudOperation.Refresh:
                    await Task.Run(() => _bridge.RefreshAsync(token), token);
                    break;
                case CloudOperation.Disconnect:
                    await Task.Run(() => _bridge.DisconnectAsync(token), token);
                    break;
                case CloudOperation.SignOut:
                    if (await _confirmSignOut(token))
                        await Task.Run(() => _bridge.SignOutAsync(token), token);
                    break;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            DiagnosticLog.Info("Cloud", $"云盘操作已取消：{operation}。");
        }
        catch (CloudLoginRequiredException)
        {
            DiagnosticLog.Warning("Cloud", "云盘授权已失效，需要重新登录。");
            RequireSignIn();
        }
        catch (CloudEncryptionException error) when (error.IsRoot && !error.IsUnconfirmed)
        {
            // 根目录受保护由网桥状态展示，已连接时仍可打开本地目录和刷新。
        }
        catch (Exception ex)
        {
            DiagnosticLog.Exception("Cloud", $"云盘操作失败：{operation}", ex);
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
            UpdateDrive(resume: HasFileSaveMessage ? save?.Listing : null);
            DiagnosticLog.Info("Cloud", $"云盘操作结束：{operation}，登录={Status.IsSignedIn}，" +
                $"连接={Status.IsConnected}，项目={Status.ItemCount}，受保护={Status.ProtectedCount}。");
        }
    }

    private static string FailureMessage(CloudOperation operation, Exception error) => error switch
    {
        CloudEncryptionException or CloudFolderException => error.Message,
        TimeoutException or OperationCanceledException => "云盘请求超时，请重试。",
        HttpRequestException => "无法连接小米云盘，请检查网络后重试。",
        _ when operation == CloudOperation.Open => "无法打开小米云盘，请检查本地文件夹是否可用。",
        _ when operation == CloudOperation.SignOut => "退出小米云服务失败，请重试。",
        _ when operation == CloudOperation.Disconnect => "无法断开云盘，请关闭占用的文件后重试。",
        _ when operation == CloudOperation.RecheckRoot => "无法确认云盘访问权限，请稍后重试。",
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
        SelectDrive(false);
        try
        {
            await Task.WhenAll(_current?.CancelAsync() ?? Task.CompletedTask, _work, _quotaWork, _fileWork);
        }
        finally
        {
            await Task.Run(async () => await _bridge.DisposeAsync());
        }
    }
}
