using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public sealed partial class DeviceSession
{
    private Task? _screenListener;
    private Task _screenOfferTask = Task.CompletedTask;
    private PendingScreen? _pendingScreen;

    private sealed class PendingScreen(ScreenInvitation invitation, CancellationToken connection, CancellationToken withdrawn)
    {
        internal ScreenInvitation Invitation { get; } = invitation;
        internal bool Cancelled => connection.IsCancellationRequested || withdrawn.IsCancellationRequested;
        internal CancellationTokenSource? Prompt { get; set; } = CancellationTokenSource.CreateLinkedTokenSource(
            connection, withdrawn);
        internal Task Dismissal { get; set; } = Task.CompletedTask;
        internal CancellationTokenSource? ClaimedBy { get; set; }
    }

    internal TimeSpan InitialScreenRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>同一设备会话只监听一次。允许窗口在确认回调内或返回成功后领取本次邀请。</summary>
    public Task ListenForScreenAsync(Func<ScreenInvitation, CancellationToken, Task<bool>> offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (transport is not IIncomingScreenTransport source) return Task.CompletedTask;
            return _screenListener ??= ListenForScreenAsync(source, offer, _stopQueries.Token);
        }
    }

    private async Task ListenForScreenAsync(IIncomingScreenTransport source,
        Func<ScreenInvitation, CancellationToken, Task<bool>> offer, CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var delay = InitialScreenRetryDelay;
        while (!token.IsCancellationRequested)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var connection = attempt.Token;
            try
            {
                await source.ListenForScreenAsync(device,
                    (invitation, withdrawn) => OfferScreen(invitation, offer, connection, withdrawn),
                    connection).ConfigureAwait(false);
            }
            catch (Exception error) when (token.IsCancellationRequested ||
                error is NotSupportedException or TransferDeviceUnavailableException)
            {
                return;
            }
            catch (Exception) { /* 连接中断和临时失败均在本次设备会话内重试。 */ }
            finally
            {
                // 先封闭旧连接的回调，再等待正在显示的邀请退出。
                await attempt.CancelAsync().ConfigureAwait(false);
                Task confirming;
                lock (_gate)
                {
                    _pendingScreen = null;
                    confirming = _screenOfferTask;
                }
                await confirming.ConfigureAwait(false);
            }

            try { await Task.Delay(delay, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
        }
    }

    private Task<bool> OfferScreen(ScreenInvitation invitation, Func<ScreenInvitation, CancellationToken, Task<bool>> offer,
        CancellationToken connection, CancellationToken withdrawn)
    {
        lock (_gate)
        {
            if (_shutdown != null || connection.IsCancellationRequested || withdrawn.IsCancellationRequested ||
                !_screenOfferTask.IsCompleted || _pendingScreen is { Cancelled: false } ||
                !_screenTask.IsCompleted || !_cameraTask.IsCompleted)
                return Task.FromResult(false);

            var pending = _pendingScreen = new PendingScreen(invitation, connection, withdrawn);
            var confirming = ConfirmScreenAsync(pending, offer);
            _screenOfferTask = confirming;
            return confirming;
        }
    }

    // 在会话锁内撤回尚未领取的邀请。提示框退出后由原确认任务释放令牌源。
    private void WithdrawScreenInvitation()
    {
        if (_pendingScreen is { Prompt: { } prompt } pending)
            pending.Dismissal = prompt.CancelAsync();
        _pendingScreen = null;
    }

    private async Task<bool> ConfirmScreenAsync(PendingScreen pending,
        Func<ScreenInvitation, CancellationToken, Task<bool>> offer)
    {
        using var prompt = pending.Prompt!;
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var accepted = false;
        try
        {
            if (!prompt.IsCancellationRequested)
                accepted = await offer(pending.Invitation, prompt.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* 提示关闭或开窗失败时拒绝本次邀请，继续监听。 */ }

        lock (_gate)
        {
            pending.Prompt = null;
            var claimed = pending.ClaimedBy != null && pending.ClaimedBy == _screenStop;
            if (accepted && _shutdown == null && !pending.Cancelled && (claimed || _pendingScreen == pending))
                return true;
            if (_pendingScreen == pending) _pendingScreen = null;
            if (claimed) StopScreen();
        }
        await pending.Dismissal.ConfigureAwait(false);
        return false;
    }
}
