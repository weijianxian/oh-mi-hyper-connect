using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class AppRelayView
{
    private readonly MainViewModel _owner;
    private readonly DeviceViewModel _model;
    private readonly TextBlock _application = Heading("");
    private readonly TextBlock _package = Detail();
    private readonly TextBlock _description = new()
    {
        TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock _origin = Heading("").Live();
    private readonly TextBlock _status = Detail().Live();
    private readonly Button _open = new() { Content = "打开网页", Style = Style("AccentButtonStyle") };
    private readonly Button _refresh = new() { Content = "重新获取" };
    private readonly CancellationTokenSource _stop = new();
    private readonly FrameworkElement _content;
    private Uri? _address;

    internal static Button Create(MainViewModel owner, DeviceViewModel? model)
    {
        var button = new Button { Content = "从手机获取", IsEnabled = model != null }
            .Named("从手机获取应用接力");
        if (model == null) return button;
        button.Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName));
        var flyout = new Flyout();
        button.Flyout = flyout;
        AppRelayView? view = null;
        flyout.Opening += (_, _) =>
        {
            view = new AppRelayView(owner, model, flyout, button.XamlRoot);
            flyout.Content = view._content;
            model.RelayDismissed += Dismiss;
        };
        flyout.Opened += async (_, _) =>
        {
            if (view != null && model.IsCurrentDevice(owner)) await view.RefreshAsync();
            else Dismiss();
        };
        flyout.Closing += (_, _) => Clear();
        flyout.Closed += (_, _) => flyout.Content = null;
        button.Unloaded += (_, _) => Dismiss();
        return button;

        void Clear()
        {
            model.RelayDismissed -= Dismiss;
            view?.Close();
            view = null;
        }

        void Dismiss()
        {
            Clear();
            flyout.Hide();
        }
    }

    private AppRelayView(MainViewModel owner, DeviceViewModel model, Flyout flyout, XamlRoot root)
    {
        _owner = owner;
        _model = model;
        _application.MaxLines = 2;
        _application.TextTrimming = TextTrimming.CharacterEllipsis;
        _origin.FlowDirection = FlowDirection.LeftToRight;
        ClearPreview();
        _refresh.IsEnabled = false;
        _refresh.Click += async (_, _) => await RefreshAsync();
        _open.Click += Open_Click;
        var close = new Button { Content = "关闭" }.OnClick((_, _) => flyout.Hide());
        var source = Detail().Bind(TextBlock.TextProperty, model, nameof(model.DeviceName));
        // 域名与打开按钮一起滚动，窄窗口中也先经过完整的网站地址。
        var body = Page(Stack(6, source, Stack(2, _application, _package), _description, _origin, _status, _open));
        body.Padding = new Thickness(0);
        body.MaxHeight = Math.Clamp(root.Size.Height - 170, 110, 370);
        _content = Stack(12, body, Inline(8, _refresh, close));
        _content.Width = Math.Clamp(root.Size.Width - 80, 220, 336);
    }

    private bool Active => !_stop.IsCancellationRequested && _model.IsCurrentDevice(_owner);

    private async Task RefreshAsync()
    {
        if (!Active) return;
        ClearPreview();
        _refresh.IsEnabled = false;
        _status.Text = "请在手机上切换网页，或从支持接力的应用分享链接…";
        var (preview, message) = await _model.GetAppRelayAsync(_stop.Token);
        if (!Active) return;
        _refresh.IsEnabled = true;
        _status.Text = message;
        if (preview == null) return;

        _application.Text = preview.Name;
        _application.Visibility = Visibility.Visible;
        if (preview.PackageName != preview.Name)
        {
            _package.Text = preview.PackageName;
            _package.Visibility = Visibility.Visible;
        }
        if (preview.Description.Length > 0 && preview.Description != preview.Name)
        {
            _description.Text = preview.Description;
            _description.Visibility = Visibility.Visible;
        }
        if (preview.WebAddress is not { } address) return;
        _address = address;
        _origin.Text = address.GetLeftPart(UriPartial.Authority);
        _origin.Visibility = _open.Visibility = Visibility.Visible;
        _open.IsEnabled = true;
        AutomationProperties.SetHelpText(_open, _origin.Text);
    }

    private async void Open_Click(object sender, RoutedEventArgs args)
    {
        if (!Active || !_open.IsEnabled || _address is not { } address) return;
        _open.IsEnabled = _refresh.IsEnabled = false;
        bool launched;
        try
        {
            launched = await Launcher.LaunchUriAsync(address, new LauncherOptions { IgnoreAppUriHandlers = true });
        }
        catch (Exception) { launched = false; }
        if (!Active || !ReferenceEquals(_address, address)) return;
        _status.Text = launched ? "已将网页交给默认浏览器。" : "无法打开网页，请检查默认浏览器设置。";
        _open.IsEnabled = _refresh.IsEnabled = true;
    }

    private void ClearPreview()
    {
        _address = null;
        _open.IsEnabled = false;
        _application.Text = _package.Text = _description.Text = _origin.Text = "";
        _application.Visibility = _package.Visibility = _description.Visibility = Visibility.Collapsed;
        _origin.Visibility = _open.Visibility = Visibility.Collapsed;
        AutomationProperties.SetHelpText(_open, "");
    }

    private void Close()
    {
        _stop.Cancel();
        _stop.Dispose();
        ClearPreview();
    }
}
