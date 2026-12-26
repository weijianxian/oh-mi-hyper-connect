using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class MainViewModel
{
    private const string PauseError = "部分设备连接未能正常关闭，请退出账号后重新登录。";
    private const string ResumeError = "无法恢复局域网互联，请退出账号后重新登录。";
    private TaskCompletionSource? _lanChange;
    private (bool Paused, CancellationToken Token) _lanRequest;

    public bool IsLanPaused => _session?.IsPaused == true;
    public bool IsChangingLanState => HasLanSession && _lanChange != null;
    public bool CanChangeLanState => HasLanSession && !IsChangingLanState;
    public bool CanRefreshDevices => CanChangeLanState && !IsLanPaused;
    public string LanAction => IsLanPaused ? "恢复" : "暂停";
    public string? LanStatus => IsChangingLanState
        ? (IsLanPaused ? "正在暂停局域网互联…" : "正在恢复局域网互联…")
        : IsLanPaused ? "局域网互联已暂停。" : null;

    private bool HasLanSession => IsSignedIn && !IsChangingAccount && !_receiveSettingsClosed && _session != null;
    private Task PendingLanChange => _lanChange?.Task ?? Task.CompletedTask;

    // 显示确认框前捕获登录会话，避免迟到的确认操作作用于另一次登录。
    internal Func<Task>? PrepareLanChange(bool paused, CancellationToken token)
    {
        if (!CanChangeLanState || _session is not { } session || session.IsPaused == paused ||
            token.IsCancellationRequested) return null;
        return () => _session == session ? SetLanPausedAsync(paused, token) : Task.CompletedTask;
    }

    public async Task SetLanPausedAsync(bool paused, CancellationToken token = default)
    {
        if (!HasLanSession || _session is not { } session || token.IsCancellationRequested) return;
        DiagnosticLog.Info("LAN", $"{(paused ? "暂停" : "恢复")}局域网互联。");
        if (_lanChange is { } pending)
        {
            _lanRequest = (paused, token);
            await pending.Task;
            return;
        }
        if (session.IsPaused == paused) return;

        var change = _lanChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _lanRequest = (paused, token);
        try
        {
            // 暂停一旦提交就等到所有旧服务退出。期间只记最后一次操作，关窗时丢弃排队的恢复。
            while (_session == session && HasLanSession && !_lanRequest.Token.IsCancellationRequested &&
                session.IsPaused != _lanRequest.Paused)
            {
                paused = _lanRequest.Paused;
                if (!paused && _disconnecting.Any(item => !item.Work.IsCompletedSuccessfully))
                {
                    Error = ResumeError;
                    return;
                }
                var work = paused ? PauseLanAsync(session) : session.ResumeAsync();
                NotifyLanState();
                await work;
                if (_session != session) return;
                ReadSnapshot();
            }
            if (_session == session && HasLanSession && Error is PauseError or ResumeError) Error = null;
        }
        catch (Exception)
        {
            DiagnosticLog.Warning("LAN", $"{(paused ? "暂停" : "恢复")}局域网互联失败。");
            if (_session == session && HasLanSession) Error = paused ? PauseError : ResumeError;
        }
        finally
        {
            _lanRequest = default;
            _lanChange = null;
            change.TrySetResult();
            NotifyLanState();
            DiagnosticLog.Info("LAN", $"局域网互联状态：暂停={session.IsPaused}。");
        }
    }

    private async Task PauseLanAsync(TransferSession session)
    {
        var network = session.PauseAsync();
        // 立即按离线快照解绑发送目标、撤销选择和预览，并让每张设备卡释放自己的服务。
        ReadSnapshot();
        var devices = Task.WhenAll(_disconnecting.Select(item => item.Work));
        await Task.WhenAll(network, devices);
        if (_session == session) _disconnecting.RemoveAll(item => item.Work.IsCompletedSuccessfully);
    }

    partial void OnIsSignedInChanged(bool value) => NotifyLanState();
    partial void OnIsChangingAccountChanged(bool value) => NotifyLanState();

    private void NotifyLanState()
    {
        OnPropertyChanged(nameof(IsLanPaused));
        OnPropertyChanged(nameof(IsChangingLanState));
        OnPropertyChanged(nameof(CanChangeLanState));
        OnPropertyChanged(nameof(CanRefreshDevices));
        OnPropertyChanged(nameof(LanStatus));
        OnPropertyChanged(nameof(LanAction));
        OnPropertyChanged(nameof(DiscoveryHint));
        OnPropertyChanged(nameof(DeviceConnectionStatus));
        RefreshCommand.NotifyCanExecuteChanged();
    }
}
