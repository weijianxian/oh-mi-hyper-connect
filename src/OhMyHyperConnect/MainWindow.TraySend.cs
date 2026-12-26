using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private async Task SendFilesFromTrayAsync()
    {
        if (_closing || !_dialogGate.Wait(0)) return;
        string[] paths;
        try
        {
            if (!_pendingCard.IsEnabled)
            {
                ShowPendingFiles("正在处理已选项目，请稍后重试。");
                return;
            }
            paths = await SendPreview.PickPathsAsync(AppWindow.Id, "我的设备",
                folder: false, sendImmediately: false, _lifetime.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (FileSelectionException error)
        {
            ShowPendingFiles(error.Message);
            return;
        }
        catch (Exception)
        {
            ShowPendingFiles("无法选择文件，请检查访问权限后重试。");
            return;
        }
        finally
        {
            // 设备选择窗口会重新申请同一把锁。
            _dialogGate.Release();
        }

        // 仅预览本次明确选择的文件，避免顺带读取资源管理器先前加入的路径。
        if (paths.Length != 0) await ShowExplorerSelectionAsync(paths, null);
    }
}
