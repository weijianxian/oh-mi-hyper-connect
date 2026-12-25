using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class MainViewModel
{
    internal const string ReceiveFolderError = "无法更改接收位置，请检查文件夹写入权限后重试。";
    private const string EnableError = "无法保存设置，自动接收未开启。请检查本机文件权限后重试。";
    private const string DisableError = "本次登录已关闭自动接收，但设置保存失败。重新登录后请检查开关。";
    private Task _autoReceiveWrite = Task.CompletedTask;

    [ObservableProperty]
    public partial string Destination { get; private set; } = destination;

    [ObservableProperty]
    public partial bool CanUseReceiveFolder { get; private set; }

    [ObservableProperty]
    public partial bool AutoReceive { get; set; }

    [ObservableProperty]
    public partial bool CanChangeAutoReceive { get; private set; }

    internal async Task ChangeReceiveFolderAsync(string folder, CancellationToken token)
    {
        if (!CanUseReceiveFolder || folder == Destination) return;
        CanUseReceiveFolder = false;
        try
        {
            var saved = await Task.Run(() => receiveSettings.SaveReceiveFolderAsync(folder, token), token);
            if (_session is { } session) session.Destination = saved;
            Destination = saved;
            if (Error == ReceiveFolderError) Error = null;
        }
        finally
        {
            CanUseReceiveFolder = true;
        }
    }

    partial void OnAutoReceiveChanged(bool value)
    {
        if (!CanChangeAutoReceive || _session is not { } session) return;
        CanChangeAutoReceive = false;
        _autoReceiveWrite = SaveAutoReceiveAsync(session, value);
    }

    private async Task SaveAutoReceiveAsync(TransferSession session, bool enabled)
    {
        // 关闭时立即恢复逐次确认，开启则等偏好成功保存。
        if (!enabled) session.AutoReceive = false;
        try
        {
            // 和设备缓存一样，退出账号或关闭窗口时等待已发起的本地写入完成。
            await Task.Run(() => receiveSettings.SaveAutoReceiveAsync(enabled, CancellationToken.None));
            if (_session != session) return;
            session.AutoReceive = enabled;
            if (Error is EnableError or DisableError) Error = null;
        }
        catch (Exception)
        {
            if (_session != session) return;
            session.AutoReceive = false;
            AutoReceive = false;
            Error = enabled ? EnableError : DisableError;
        }
        finally
        {
            if (_session == session) CanChangeAutoReceive = true;
        }
    }
}
