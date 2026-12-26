using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Shell;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class ExplorerMenuSettings
{
    private const string Label = "添加到资源管理器的经典右键菜单";
    private const string Description = $"右键单击文件，选择“{ExplorerMenu.Caption}”。Windows 11 中请先点“显示更多选项”。";
    private readonly CancellationToken _lifetime;
    private readonly TextBlock _hint = Detail(Description).Live();
    private readonly ToggleSwitch _toggle = new ToggleSwitch
    {
        MinWidth = 0, OnContent = "", OffContent = "", IsEnabled = false
    }.Named(Label);
    private readonly Button _retry = new Button { Content = "刷新", Visibility = Visibility.Collapsed }
        .Named("重新读取右键菜单设置");

    internal Border View { get; }
    internal Task PendingSave { get; private set; }

    internal ExplorerMenuSettings(CancellationToken lifetime)
    {
        _lifetime = lifetime;
        View = Card(Columns(16, [Auto, Star, Auto], Glyph("\uE8B7", 22),
            Stack(3, new TextBlock { Text = Label, TextWrapping = TextWrapping.Wrap }, _hint).Centered(),
            new Grid { Children = { _toggle, _retry } }.Centered()));
        _toggle.Toggled += (_, _) =>
        {
            if (!_toggle.IsEnabled || _lifetime.IsCancellationRequested) return;
            PendingSave = ApplyAsync(_toggle.IsOn ? ExplorerMenuAction.Enable : ExplorerMenuAction.Disable);
        };
        _retry.Click += (_, _) => PendingSave = ApplyAsync(ExplorerMenuAction.Refresh);
        PendingSave = ApplyAsync(ExplorerMenuAction.Refresh);
    }

    private async Task ApplyAsync(ExplorerMenuAction action)
    {
        _toggle.IsEnabled = false;
        _retry.IsEnabled = false;
        try
        {
            var enabled = await Task.Run(() => ExplorerMenu.Apply(action, _lifetime), _lifetime);
            if (_lifetime.IsCancellationRequested) return;
            _hint.Text = Description;
            _toggle.IsOn = enabled;
            _retry.Visibility = Visibility.Collapsed;
            _toggle.Visibility = Visibility.Visible;
            _toggle.IsEnabled = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_lifetime.IsCancellationRequested) return;
            _hint.Text = error switch
            {
                InvalidDataException => "同名菜单由其他副本使用或内容已变化，请检查后刷新。",
                NotSupportedException => "请保留程序原名 OhMyHyperConnect.exe，并从路径中不含 % 的目录启动。",
                _ => "无法更新右键菜单，请检查当前用户的注册表权限后刷新。"
            };
            _toggle.Visibility = Visibility.Collapsed;
            _retry.Visibility = Visibility.Visible;
            _retry.IsEnabled = true;
        }
    }
}
