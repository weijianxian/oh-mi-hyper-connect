using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class CloudViewModel
{
    internal Func<string, CancellationToken, Task<string?>>? PickDriveFilePath { private get; init; }
    internal CreateCloudFileSave? CreateDriveFileSave { private get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFileSaveMessage))]
    public partial string? FileSaveMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSavedFile))]
    internal partial string? SavedFilePath { get; private set; }

    internal bool SupportsFileSave => PickDriveFilePath != null && CreateDriveFileSave != null;
    public bool CanSaveFile => SupportsFileSave && IsIdle && !ReadingFiles;
    public bool HasFileSaveMessage => FileSaveMessage != null;
    public bool HasSavedFile => SavedFilePath != null;

    internal Task SaveFileAsync(CloudFileListing listing, CloudEntry entry)
    {
        if (!CanSaveFile || !IsCurrent(listing) || entry.Item.IsFolder ||
            !listing.Entries.Contains(entry, ReferenceEqualityComparer.Instance))
            return Task.CompletedTask;
        _work = RunAsync(CloudOperation.SaveFile, null, (listing, entry));
        return _work;
    }

    private async Task SaveFileCoreAsync(CloudFileListing listing, CloudEntry entry, CancellationToken token)
    {
        var name = Path.GetFileName(entry.RelativePath);
        SavedFilePath = null;
        FileSaveMessage = $"正在选择「{name}」的保存位置…";
        string? path = null;
        string message;
        try
        {
            // 在系统选择器可能重入之前先让宿主持有本次任务，以便关窗时等待清理。
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            path = await PickDriveFilePath!(name, token);
            token.ThrowIfCancellationRequested();
            if (path == null) message = "已取消另存。";
            else
            {
                if (!IsCurrent(listing)) throw new CloudItemAccessException();
                FileSaveMessage = $"正在下载并校验「{name}」…";
                await Task.Run(() => _bridge.SaveFileAsync(listing, entry, path, CreateDriveFileSave!, token), token);
                message = $"已保存到 {path}";
            }
        }
        catch (CloudLoginRequiredException) { throw; }
        catch (Exception error)
        {
            message = error switch
            {
                CloudEncryptionException => error.Message,
                CloudItemAccessException => "无法读取此文件，请刷新云盘后重试。",
                CloudFolderException => error.Message,
                _ when !_bridge.IsCurrent(listing) => "云盘访问权限已变化，请重新选择文件。",
                _ when token.IsCancellationRequested => "已取消另存。",
                _ when path == null => "无法打开保存窗口，请重试。",
                PathTooLongException => "保存路径过长，请缩短文件名或选择其他文件夹。",
                UnauthorizedAccessException => "无法写入所选位置，请检查文件夹权限。",
                InvalidDataException when entry.Item is { Sha1: null, Size: > 0 } =>
                    "云端缺少文件校验信息，请刷新云盘后重试。",
                InvalidDataException or EndOfStreamException => "文件已变化或校验失败，请刷新云盘后重试。",
                TimeoutException or OperationCanceledException => "下载超时，请重试。",
                HttpRequestException => "下载中断，请检查网络后重试。",
                _ => "另存失败，请检查保存位置和可用空间后重试。"
            };
            path = null;
        }

        // 切走页面会清空本次反馈，即使在取消完成前切回来，也不恢复旧路径。
        if (_closed || _lifetime.IsCancellationRequested || !HasFileSaveMessage) return;
        FileSaveMessage = message;
        SavedFilePath = path;
    }

    internal async Task OpenSavedFolderAsync(Func<string, CancellationToken, Task<bool>> open)
    {
        if (!ShowFiles || !IsIdle || SavedFilePath is not { } path) return;
        try
        {
            if (await open(Path.GetDirectoryName(path)!, _lifetime)) return;
        }
        catch (Exception) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception) { }
        if (ReferenceEquals(path, SavedFilePath) && !_closed)
            FileSaveMessage = $"无法打开保存位置，请在资源管理器中查看 {path}";
    }
}
