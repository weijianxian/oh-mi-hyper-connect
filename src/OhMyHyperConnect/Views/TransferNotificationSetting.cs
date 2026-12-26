using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Devices;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class TransferNotificationSetting
{
    private const string Label = "文件互传结果通知";
    private const string Description = "主窗口在后台时，显示文件收发成功或失败的通知。隐藏通知内容时仅显示结果。";
    private readonly WindowsPhoneNotifications _notifications;
    private readonly Action _changed;
    private readonly ToggleSwitch _toggle = new ToggleSwitch
    {
        MinWidth = 0, OffContent = "", OnContent = "", IsEnabled = false
    }.Named(Label);
    private readonly TextBlock _hint = Detail(Description).Live();

    internal Border View { get; }
    internal bool Enabled { get; private set; }
    internal Task PendingSave { get; private set; }

    internal TransferNotificationSetting(WindowsPhoneNotifications notifications, Action changed)
    {
        _notifications = notifications;
        _changed = changed;
        View = Card(Columns(16, [Auto, Star, Auto], Glyph("\uE8AB", 22),
            Stack(3, new TextBlock { Text = Label, TextWrapping = TextWrapping.Wrap }, _hint).Centered(), _toggle));
        // 登录启动时窗口可能一直隐藏，不能依赖设置页的 Loaded 事件。
        PendingSave = LoadAsync();
    }

    private async Task LoadAsync()
    {
        var (enabled, readable) = await _notifications.ReadTransferSettingAsync();
        Enabled = _toggle.IsOn = enabled;
        if (!readable) _hint.Text = "无法读取设置，已暂时关闭互传通知。请检查本机应用数据目录权限。";
        _toggle.Toggled += Save;
        _toggle.IsEnabled = true;
    }

    private void Save(object sender, RoutedEventArgs args)
    {
        if (!_toggle.IsEnabled) return;
        _toggle.IsEnabled = false;
        PendingSave = SaveAsync(_toggle.IsOn);
    }

    private async Task SaveAsync(bool enabled)
    {
        if (!enabled)
        {
            Enabled = false;
            _changed();
        }
        try
        {
            await _notifications.SetTransferSettingAsync(enabled);
            _hint.Text = Description;
            if (enabled)
            {
                Enabled = true;
                _changed();
            }
        }
        catch (Exception)
        {
            _toggle.IsOn = false;
            _hint.Text = enabled
                ? "无法开启互传通知，请检查本机应用数据目录权限。"
                : "本次已关闭互传通知，设置保存失败，重启后可能恢复。";
        }
        finally { _toggle.IsEnabled = true; }
    }

    internal void ReportSubmission(string? error) => _hint.Text = error ?? Description;
}
