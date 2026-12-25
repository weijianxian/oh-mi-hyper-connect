using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Cloud;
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
            ShowCloudSignInAsync, ChooseCloudFolderAsync, ConfirmCloudSignOutAsync),
            new CloudLibraryViewModel(OpenCloudItemAsync));
    }

    private Task RestoreCloudAsync() => _cloudPage.Model.RestoreAsync();

    private Task CloseCloudAsync() => _cloudPage.CloseAsync();

    private async Task<string?> OpenCloudItemAsync(CloudLibrary library, CloudService service,
        CloudServiceItem item, CancellationToken token)
    {
        await using var dialog = new CloudItemDialog(library, service, item, token);
        var result = await ShowDialogAsync(dialog, token);
        if (dialog.AccessFailure is { } denied) throw denied;
        if (result != ContentDialogResult.Primary) return null;
        var folder = await PickCloudFolderAsync("选择原件的保存位置", "保存到此文件夹", token);
        if (folder == null) return null;
        var downloaded = await dialog.OpenDownloadedMediaAsync();
        return await Task.Run(() => CloudMediaFiles.SaveAsync(folder, item,
            (output, ct) => downloaded == null ? library.DownloadAsync(item, output, ct) :
                downloaded.CopyToAsync(output, ct), token), token);
    }

    private async Task ShowCloudSignInAsync(CancellationToken token)
    {
        var dialog = new SignInDialog("登录小米云服务", _cloudPage.Model.SignInAsync, token);
        try
        {
            await ShowDialogAsync(dialog, token);
        }
        finally
        {
            await dialog.FinishAsync();
        }
    }

    private Task<string?> ChooseCloudFolderAsync(CancellationToken token) =>
        PickCloudFolderAsync("选择云盘的上级文件夹", "选择并连接", token);

    private async Task<string?> PickCloudFolderAsync(string title, string confirm, CancellationToken token)
    {
        await _dialogGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            var picker = new FolderPicker(AppWindow.Id)
            {
                Title = title,
                CommitButtonText = confirm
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
            Title = "退出小米云服务？",
            Content = "将断开云盘连接并清除本机保存的云服务授权。下次使用云盘、相册、录音或笔记时需要重新扫码登录。",
            PrimaryButtonText = "退出云服务",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await ShowDialogAsync(dialog, token) == ContentDialogResult.Primary;
    }
}
