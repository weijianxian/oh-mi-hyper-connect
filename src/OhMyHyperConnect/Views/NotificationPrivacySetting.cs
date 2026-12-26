using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Devices;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

/// <summary>由宿主传入正在接收手机通知的同一个实例。退出时可等待 PendingSave。</summary>
internal sealed class NotificationPrivacySetting
{
    private const string Label = "隐藏通知内容";
    private const string Description = "手机通知只显示应用和设备名称，文件互传通知只显示收发结果。";
    private readonly WindowsPhoneNotifications _notifications;
    private readonly ToggleSwitch _toggle = new ToggleSwitch
    {
        MinWidth = 0, OffContent = "", OnContent = "", IsEnabled = false
    }.Named(Label);
    private readonly TextBlock _hint = Detail(Description).Live();

    internal Border View { get; }
    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    internal NotificationPrivacySetting(WindowsPhoneNotifications notifications)
    {
        _notifications = notifications;
        View = Card(Columns(16, [Auto, Star, Auto], Glyph("\uEA8F", 22),
            Stack(3, new TextBlock { Text = Label, TextWrapping = TextWrapping.Wrap }, _hint).Centered(), _toggle));
        View.Loaded += Load;
    }

    private async void Load(object sender, RoutedEventArgs args)
    {
        View.Loaded -= Load;
        var (hidden, readable) = await _notifications.ReadPrivacyAsync();
        _toggle.IsOn = hidden;
        if (!readable) _hint.Text = "无法读取设置，已暂时隐藏新通知内容。请检查本机应用数据目录权限。";
        _toggle.Toggled += Save;
        _toggle.IsEnabled = true;
    }

    private void Save(object sender, RoutedEventArgs args)
    {
        if (!_toggle.IsEnabled) return;
        _toggle.IsEnabled = false;
        PendingSave = SaveAsync(_toggle.IsOn);
    }

    private async Task SaveAsync(bool hidden)
    {
        try
        {
            await _notifications.SetHideContentAsync(hidden);
            _hint.Text = Description;
        }
        catch (Exception)
        {
            _toggle.IsOn = !hidden;
            _hint.Text = "设置保存失败，请检查本机应用数据目录权限后重试。";
        }
        finally { _toggle.IsEnabled = true; }
    }
}
