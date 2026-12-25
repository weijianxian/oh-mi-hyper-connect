using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Dialogs;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private readonly CloudPage _cloudPage;

    private CloudPage CreateCloudPage(CloudBridge bridge)
    {
        var dispatcher = DispatcherQueue;
        return new CloudPage(new CloudViewModel(bridge, _lifetime.Token, action => dispatcher.TryEnqueue(() => action()),
            ShowCloudSignInAsync, ChooseCloudFolderAsync, ConfirmCloudSignOutAsync));
    }

    private Task RestoreCloudAsync() => _cloudPage.Model.RestoreAsync();

    private Task CloseCloudAsync() => _cloudPage.Model.DisposeAsync().AsTask();

    private async Task ShowCloudSignInAsync(CancellationToken token)
    {
        var dialog = new SignInDialog("登录小米云盘", _cloudPage.Model.SignInAsync, token);
        try
        {
            await ShowDialogAsync(dialog, token);
        }
        finally
        {
            await dialog.FinishAsync();
        }
    }

    private async Task<string?> ChooseCloudFolderAsync(CancellationToken token)
    {
        await _dialogGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            var picker = new FolderPicker(AppWindow.Id)
            {
                Title = "选择云盘的上级文件夹",
                CommitButtonText = "选择并连接"
            };
            var folder = await picker.PickSingleFolderAsync().AsTask(token);
            return folder?.Path;
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    private async Task<bool> ConfirmCloudSignOutAsync(CancellationToken token)
    {
        var dialog = new ContentDialog
        {
            Title = "退出云盘授权？",
            Content = "将断开云盘连接并清除本机保存的云盘授权。下次使用时需要重新扫码登录。",
            PrimaryButtonText = "退出云盘授权",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await ShowDialogAsync(dialog, token) == ContentDialogResult.Primary;
    }
}
