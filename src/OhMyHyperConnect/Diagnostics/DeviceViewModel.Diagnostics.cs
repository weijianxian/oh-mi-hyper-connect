namespace OhMyHyperConnect.ViewModels;

public sealed partial class DeviceViewModel
{
    // 连接期间任务也在运行。开关表达用户意愿，断线后仍可能保持开启。
    internal bool ClipboardTaskRunning => ClipboardEnabled && !_clipboardWork.IsCompleted;
    internal bool NotificationTaskRunning => NotificationsEnabled && !_notificationWork.IsCompleted;
    internal bool HasScreenError => _screenError != null;
}
