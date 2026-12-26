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
            ShowCloudSignInAsync, ChooseCloudFolderAsync, ConfirmCloudSignOutAsync)
            {
                PickDriveFilePath = (name, token) =>
                    CloudFileBrowser.PickSavePathAsync(AppWindow.Id, _dialogGate, name, token),
                CreateDriveFileSave = CloudFileSave.Create
            },
            new CloudLibraryViewModel(OpenCloudItemAsync, VerifyCloudDeviceAsync,
                token => PickCloudFolderAsync("选择原件的保存位置", "保存到此文件夹", token), CloudMediaFiles.SaveAsync)
            {
                SaveMediaBackup = CloudMediaFiles.SaveBackupAsync,
                PlanMediaBackup = CloudMediaFiles.PlanBackupAsync,
                ConfirmMediaBackup = (backup, token) =>
                    CloudMediaBar.ConfirmBackupAsync(backup, ShowDialogAsync, token),
                PickNoteExportFolder = (count, token) => PickCloudFolderAsync(
                    $"导出 {count} 篇笔记为 Markdown", "导出到此文件夹", token),
                SaveNoteMarkdown = CloudNoteFiles.SaveAsync,
                SaveNoteArchive = CloudNoteFiles.SaveArchiveAsync,
                CreateNoteFolderExport = CloudNoteFiles.CreateFolderExport,
                ShowNoteImage = (library, item, image, token) =>
                    CloudNoteImagePreview.ShowAsync(library, item, image, ShowDialogAsync, token)
            }, FindDevicesAsync, ShowTrashAsync, _lifetime.Token);

        async Task ShowTrashAsync(CloudTrashSource source, CancellationToken token)
        {
            try { await CloudTrashDialog.OpenAsync(bridge, source, ShowDialogAsync, token); }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception) { ViewModel.Error = "无法打开最近删除窗口，请稍后重试。"; }
        }

        async Task FindDevicesAsync(CancellationToken token)
        {
            try { await CloudFindDevicesDialog.OpenAsync(bridge, ShowDialogAsync, token); }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception) { ViewModel.Error = "无法打开查找设备窗口，请稍后重试。"; }
        }
    }

    private Task RestoreCloudAsync() => _cloudPage.Model.RestoreAsync();

    private Task CloseCloudAsync() => _cloudPage.CloseAsync();

    private async Task<string?> OpenCloudItemAsync(CloudLibrary library, CloudService service,
        CloudServiceItem item, CloudLibraryViewModel.GalleryPosition? gallery, CancellationToken token)
    {
        CloudItemDialog.PreviewAction? resume = null;
        do
        {
            token.ThrowIfCancellationRequested();
            await using var dialog = new CloudItemDialog(library, service, item, token, gallery) { Resume = resume };
            var result = await ShowDialogAsync(dialog, token);
            if (dialog.AccessFailure is { } denied) throw denied;
            if (result == ContentDialogResult.Primary)
                return await SaveCloudItemAsync(library, service, item, dialog, token);
            if (result != ContentDialogResult.Secondary) return null;
            resume = dialog.VerificationTarget;
            // 先关闭并释放预览，再显示验证窗口。只有用户点击「验证设备」才会进入这里。
        } while (resume.HasValue && await VerifyCloudDeviceAsync(library, service, token));
        return null;
    }

    private async Task<string?> SaveCloudItemAsync(CloudLibrary library, CloudService service,
        CloudServiceItem item, CloudItemDialog dialog, CancellationToken token)
    {
        var folder = await PickCloudFolderAsync("选择原件的保存位置", "保存到此文件夹", token);
        if (folder == null) return null;
        var downloaded = await dialog.OpenDownloadedMediaAsync();
        Task<string> SaveAsync() => Task.Run(() => CloudMediaFiles.SaveAsync(folder, item,
            (output, ct) => downloaded == null ? library.DownloadAsync(item, output, ct) :
                downloaded.CopyToAsync(output, ct), token), token);

        try { return await SaveAsync(); }
        catch (CloudVerificationRequiredException) when (library.SupportsVerification(service))
        {
            // 首次保存的临时文件已清理。验证成功后沿用选定目录，用全新的流再保存一次。
            if (!await VerifyCloudDeviceAsync(library, service, token)) return null;
            return await SaveAsync();
        }
    }

    private async Task<bool> VerifyCloudDeviceAsync(CloudLibrary library, CloudService service, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!library.SupportsVerification(service)) return false;
        await using var dialog = new CloudVerificationDialog(library, service, token);
        await ShowDialogAsync(dialog, token);
        return dialog.Verified;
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
