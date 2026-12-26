using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

public sealed partial class DeviceViewModel
{
    private const string RemoteFileDescription = "浏览手机授权的目录和分类，下载到电脑";
    private RemoteFileViewModel? _remoteFiles;

    [ObservableProperty]
    public partial string RemoteFileStatus { get; private set; } = RemoteFileDescription;

    internal bool CanBrowseRemoteFiles => !_disposed && session.SupportsRemoteFiles;

    internal void OpenRemoteFiles(Action<RemoteFileViewModel> open)
    {
        if (!CanBrowseRemoteFiles) return;
        DiagnosticLog.Info("RemoteFiles", "打开手机文件窗口。");
        if (_remoteFiles != null)
        {
            _remoteFiles.Activate();
            return;
        }

        var model = new RemoteFileViewModel(session);
        _remoteFiles = model;
        try
        {
            RemoteFileStatus = RemoteFileDescription;
            open(model);
        }
        catch (Exception)
        {
            ReleaseRemoteFiles(model);
            RemoteFileStatus = "无法打开手机文件窗口，请重试。";
        }
    }

    internal void ReleaseRemoteFiles(RemoteFileViewModel model)
    {
        DiagnosticLog.Info("RemoteFiles", "关闭手机文件窗口。");
        if (_remoteFiles == model) _remoteFiles = null;
        model.Stop();
    }
}
