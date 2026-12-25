using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class CloudPage
{
    private readonly Button _primary = new() { Style = Style("AccentButtonStyle") };
    private readonly HyperlinkButton _webLink = CreateWebLink();

    internal FrameworkElement View { get; }
    internal CloudViewModel Model { get; }

    internal static HyperlinkButton CreateWebLink() => new()
    {
        Content = "打开小米云服务网页版",
        NavigateUri = new Uri("https://i.mi.com/")
    };

    internal CloudPage(CloudViewModel model)
    {
        Model = model;
        var error = new InfoBar
        {
            Severity = InfoBarSeverity.Error,
            ActionButton = ActionButton(new Button { Content = "重试" }, model.RetryAsync)
        }.Bind(InfoBar.MessageProperty, model, nameof(model.Error))
            .Bind(InfoBar.IsOpenProperty, model, nameof(model.HasError))
            .VisibleWhen(model, nameof(model.HasError));
        error.CloseButtonClick += (_, _) => model.DismissError();

        var indicator = new Grid
        {
            Width = 24,
            Children =
            {
                Glyph("\uE753", 22).VisibleWhen(model, nameof(model.IsIdle)),
                new ProgressRing { Width = 20, Height = 20 }
                    .Bind(ProgressRing.IsActiveProperty, model, nameof(model.IsBusy))
            }
        };
        var status = Heading("").Live().Bind(TextBlock.TextProperty, model, nameof(model.StatusText));
        var cancel = new Button { Content = "取消", Command = model.CancelCommand }
            .VisibleWhen(model, nameof(model.CanCancel));
        var description = Detail().Bind(TextBlock.TextProperty, model, nameof(model.Description));
        var header = Columns(12, [Auto, Star, Auto], indicator.Centered(), Stack(3, status, description), cancel);
        var path = Detail().Bind(TextBlock.TextProperty, model, nameof(model.RootPath))
            .Bind(ToolTipService.ToolTipProperty, model, nameof(model.RootPath))
            .VisibleWhen(model, nameof(model.IsConnected));
        path.IsTextSelectionEnabled = true;

        ActionButton(_primary, model.PrimaryAsync).Bind(ContentControl.ContentProperty, model, nameof(model.PrimaryText));
        var refresh = ActionButton(new Button { Content = Glyph("\uE72C", 16) }.Tip("刷新云盘").Named("刷新云盘"),
            () => model.StartAsync(CloudOperation.Refresh)).VisibleWhen(model, nameof(model.IsConnected));
        var disconnect = ActionButton(new Button { Content = "断开连接" },
            () => model.StartAsync(CloudOperation.Disconnect)).VisibleWhen(model, nameof(model.IsConnected));
        var signOut = ActionButton(new Button { Content = "退出云盘授权" },
            () => model.StartAsync(CloudOperation.SignOut));
        var otherAccount = ActionButton(new Button { Content = "登录其他账号" }, model.PrimaryAsync)
            .VisibleWhen(model, nameof(model.ShowOtherAccount));

        var drive = Card(Stack(12, header,
            Detail("在所选文件夹中创建云盘目录，连接后可从资源管理器左侧的「小米云盘」打开。")
                .VisibleWhen(model, nameof(model.NeedsFolder)),
            path, Inline(8, _primary, refresh).VisibleWhen(model, nameof(model.ShowLocalActions)),
            _webLink.VisibleWhen(model, nameof(model.ShowWebLink))));
        View = Page(Stack(12, error, drive, otherAccount,
            Inline(8, disconnect, signOut).VisibleWhen(model, nameof(model.IsSignedIn))));
        View.Visibility = Visibility.Collapsed;
    }

    private Button ActionButton(Button button, Func<Task> execute) =>
        button.Bind(Control.IsEnabledProperty, Model, nameof(Model.IsIdle)).OnClick(async (_, _) =>
        {
            await execute();
            if (View.Visibility != Visibility.Visible || !Model.IsIdle) return;
            if (button.Focus(FocusState.Programmatic)) return;
            if (Model.ShowLocalActions) _primary.Focus(FocusState.Programmatic);
            else _webLink.Focus(FocusState.Programmatic);
        });
}
