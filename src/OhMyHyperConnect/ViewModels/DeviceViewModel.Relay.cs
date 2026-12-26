using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class DeviceViewModel
{
    public string RelayStatus => "用电脑的默认浏览器打开手机网页";
    internal event Action? RelayDismissed;

    internal void DismissRelay() => RelayDismissed?.Invoke();

    internal async Task<(AppRelayPreview? Preview, string Message)> GetAppRelayAsync(CancellationToken token)
    {
        DiagnosticLog.Info("Relay", "请求应用接力。");
        try
        {
            var preview = await session.GetAppRelayAsync(token);
            DiagnosticLog.Info("Relay", preview switch
            {
                null => "未收到应用接力信息。",
                { AddressRejected: true } => "应用接力地址被拒绝。",
                { WebAddress: null } => "应用接力只含应用信息，没有网页。",
                _ => "已收到应用接力网页。"
            });
            return (preview, preview switch
            {
                null => "暂未收到接力信息。请点击“重新获取”，再在手机上切换网页或分享链接。",
                { AddressRejected: true } => "手机发来的地址无效，或不属于 HTTP 或 HTTPS 网页。",
                { WebAddress: null } => "手机只发来了应用信息，暂时没有可接力的网页。",
                _ => "请核对网站地址后再打开。"
            });
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            DiagnosticLog.Info("Relay", "应用接力已取消。");
            return (null, "已取消获取。");
        }
        catch (TransferDeviceUnavailableException error)
        {
            DiagnosticLog.Warning("Relay", "应用接力设备不可用。");
            return (null, error.Message);
        }
        catch (NotSupportedException)
        {
            DiagnosticLog.Warning("Relay", "当前连接不支持应用接力。");
            return (null, "当前连接不支持应用接力。");
        }
        catch (TimeoutException)
        {
            DiagnosticLog.Warning("Relay", "应用接力超时。");
            return (null, "获取超时，请检查手机连接后重试。");
        }
        catch (InvalidOperationException)
        {
            DiagnosticLog.Warning("Relay", "应用接力连接不可用。");
            return (null, "当前连接暂不可用，请稍后重新获取。");
        }
        catch (InvalidDataException)
        {
            DiagnosticLog.Warning("Relay", "应用接力数据无效。");
            return (null, "无法读取手机发来的接力信息，请重试。");
        }
        catch (IOException)
        {
            DiagnosticLog.Warning("Relay", "应用接力连接断开。");
            return (null, "应用接力连接已断开，请重新获取。");
        }
        catch (Exception error)
        {
            DiagnosticLog.Exception("Relay", "应用接力失败", error);
            return (null, "无法获取应用接力，请检查手机的互联互通设置后重试。");
        }
    }
}
