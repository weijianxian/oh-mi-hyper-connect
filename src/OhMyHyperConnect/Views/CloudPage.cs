using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class CloudPage
{
    private readonly Button _primary = new() { Style = Style("AccentButtonStyle") };
    private readonly Button _moreServices;
    private CancellationTokenSource? _serviceRequest;
    private Task _serviceWork = Task.CompletedTask;
    private readonly HyperlinkButton _webLink = CreateWebLink();
    private readonly Expander _quotaDetails = new Expander
    {
        Header = new TextBlock { Text = "分类占用明细", TextWrapping = TextWrapping.Wrap },
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        MinWidth = 0
    }.Named("云空间分类占用明细");
    private readonly ScrollViewer _drivePage;
    private readonly CloudLibraryView _library;
    private CloudService? _service;

    internal FrameworkElement View { get; }
    internal StackPanel Actions { get; }
    internal CloudViewModel Model { get; }

    internal static Uri WebAddress(CloudService? service) => new(service switch
    {
        CloudService.Recordings => "https://i.mi.com/record",
        CloudService.Notes or CloudService.Todos => "https://i.mi.com/note/h5#/",
        CloudService.Gallery => "https://i.mi.com/gallery/h5#/photo",
        CloudService.Albums => "https://i.mi.com/gallery/h5#/album",
        _ => "https://i.mi.com/"
    });

    internal static HyperlinkButton CreateWebLink(CloudService? service = null) => new()
    {
        Content = "打开小米云服务网页版",
        NavigateUri = WebAddress(service)
    };

    internal CloudPage(CloudViewModel model, CloudLibraryViewModel libraryModel,
        Func<CancellationToken, Task> findDevices,
        Func<CloudTrashSource, CancellationToken, Task> showTrash, CancellationToken lifetime)
    {
        Model = model;
        _moreServices = MoreServices(findDevices, showTrash, lifetime);
        _library = new CloudLibraryView(libraryModel);
        Actions = Inline(6, _library.Actions, _moreServices);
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
        var description = Detail().Bind(TextBlock.TextProperty, model, nameof(model.Description))
            .VisibleWhen(model, nameof(model.IsSignedIn));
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
        var signOut = ActionButton(new Button { Content = "退出云服务" },
            () => model.StartAsync(CloudOperation.SignOut));
        var otherAccount = ActionButton(new Button { Content = "登录其他账号" }, model.PrimaryAsync)
            .VisibleWhen(model, nameof(model.ShowOtherAccount));

        var drive = Card(Stack(12, header,
            Detail("在所选文件夹中创建云盘目录，连接后可从资源管理器左侧的「小米云盘」打开。")
                .VisibleWhen(model, nameof(model.NeedsFolder)),
            path, Inline(8, _primary, refresh).VisibleWhen(model, nameof(model.ShowLocalActions)),
            _webLink.VisibleWhen(model, nameof(model.ShowWebLink))));
        var browser = new CloudFileBrowser(model);
        _drivePage = Page(Stack(12, error, drive, otherAccount, QuotaCard(), browser.View,
            Inline(8, disconnect, signOut).VisibleWhen(model, nameof(model.IsSignedIn))));
        View = new Grid { Children = { _drivePage, _library.View } };
        Model.PropertyChanged += OnAccountChanged;
        Select(drive: false, service: null);
    }

    internal void Select(bool drive, CloudService? service)
    {
        if (!drive && service == null || service != _service) _serviceRequest?.Cancel();
        _service = service;
        Model.SelectDrive(drive);
        _webLink.NavigateUri = WebAddress(service);
        View.Visibility = Actions.Visibility = drive || service.HasValue ? Visibility.Visible : Visibility.Collapsed;
        UpdateSection();
    }

    private void OnAccountChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(Model.IsSignedIn)) UpdateSection();
        if (args.PropertyName == nameof(Model.Quota)) UpdateQuotaDetails();
        if (args.PropertyName == nameof(Model.ShowQuota) && !Model.ShowQuota) _quotaDetails.IsExpanded = false;
    }

    private void UpdateSection()
    {
        var content = _service.HasValue ? Model.Library : null;
        _drivePage.Visibility = content == null ? Visibility.Visible : Visibility.Collapsed;
        _library.View.Visibility = _library.Actions.Visibility = content == null ? Visibility.Collapsed : Visibility.Visible;
        _library.Select(content, _service ?? CloudService.Gallery);
    }

    internal async Task CloseAsync()
    {
        Model.PropertyChanged -= OnAccountChanged;
        _serviceRequest?.Cancel();
        Model.SelectDrive(false);
        try { await Task.WhenAll(_library.CloseAsync(), _serviceWork); }
        finally { await Model.DisposeAsync(); }
    }

    private Border QuotaCard()
    {
        var model = Model;
        var refresh = new Button { Content = Glyph("\uE72C", 16), Style = Style("SubtleButtonStyle") }
            .Named("刷新云空间用量").Tip("刷新云空间用量").OnClick((_, _) => model.RefreshQuota())
            .VisibleWhen(model, nameof(model.CanReadQuota));
        var cancel = new Button { Content = Glyph("\uE711", 16), Style = Style("SubtleButtonStyle") }
            .Named("取消读取云空间").Tip("取消读取云空间").OnClick((_, _) => model.CancelQuota())
            .VisibleWhen(model, nameof(model.ReadingQuota));
        var usage = Detail().Live().Bind(TextBlock.TextProperty, model, nameof(model.QuotaText));
        var progress = new ProgressBar { Maximum = 100 }.Named("云空间用量")
            .Bind(ProgressBar.ValueProperty, model, nameof(model.QuotaPercent))
            .VisibleWhen(model, nameof(model.HasQuota));
        UpdateQuotaDetails();
        return Card(Stack(10, Columns(8, [Star, Auto], Stack(4, Heading("小米云空间"), usage),
                new Grid { Children = { refresh, cancel } }), progress, _quotaDetails))
            .VisibleWhen(model, nameof(model.ShowQuota));
    }

    private void UpdateQuotaDetails()
    {
        if (Model.Quota is not { Details.Count: > 0 } quota)
        {
            _quotaDetails.Visibility = Visibility.Collapsed;
            _quotaDetails.Content = null;
            return;
        }

        var rows = Stack(8);
        if (quota.HasMoreDetails) rows.Children.Add(Detail($"仅显示云服务返回的前 {quota.Details.Count} 个有效分类。"));
        foreach (var item in quota.Details.OrderByDescending(item => item.UsedBytes))
        {
            var name = new TextBlock { Text = item.Name, TextWrapping = TextWrapping.Wrap };
            var size = new TextBlock
            {
                Text = FileItem.FormatSize(item.UsedBytes),
                TextAlignment = TextAlignment.Right,
                TextWrapping = TextWrapping.Wrap
            };
            rows.Children.Add(Columns(12, [Star, Star], name, size));
        }
        _quotaDetails.Content = rows;
        _quotaDetails.Visibility = Visibility.Visible;
    }

    private Button MoreServices(Func<CancellationToken, Task> findDevices,
        Func<CloudTrashSource, CancellationToken, Task> showTrash, CancellationToken lifetime)
    {
        static HyperlinkButton Link(string label, string path) => new HyperlinkButton
        {
            Content = Inline(12, new TextBlock { Text = label }, Glyph("\uE8A7", 12)),
            NavigateUri = new Uri("https://i.mi.com/" + path)
        }.Named($"在浏览器中打开{label}");
        var flyout = new Flyout();
        var devices = ServiceButton("查找设备", "\uE772", findDevices);
        var trash = ServiceButton("最近删除", "\uE74D", token =>
            showTrash(_service switch
            {
                CloudService.Gallery or CloudService.Albums => CloudTrashSource.Gallery,
                CloudService.Recordings => CloudTrashSource.Recordings,
                _ => CloudTrashSource.Drive
            }, token));
        flyout.Content = Stack(4, devices, trash, CreateWebLink(), Link("通讯录", "contact/h5#/full"),
            Link("短信", "sms/h5"), Link("查找设备网页版", "find"));

        Button ServiceButton(string label, string icon, Func<CancellationToken, Task> open)
        {
            var button = new Button
            {
                Content = Inline(12, Glyph(icon, 16), new TextBlock { Text = label }),
                Style = Style("SubtleButtonStyle"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left
            }.Named(label).Bind(Control.IsEnabledProperty, Model, nameof(Model.IsIdle));
            button.Click += async (_, _) =>
            {
                if (!Model.IsIdle || _serviceRequest != null || lifetime.IsCancellationRequested) return;
                flyout.Hide();
                using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                _serviceRequest = request;
                try
                {
                    _serviceWork = open(request.Token);
                    await _serviceWork;
                }
                finally
                {
                    _serviceRequest = null;
                    _serviceWork = Task.CompletedTask;
                }
            };
            return button;
        }

        return new Button
        {
            Content = Glyph("\uE712", 18), Style = Style("SubtleButtonStyle"), Flyout = flyout
        }.Named("更多小米云服务").Tip("更多小米云服务");
    }

    private Button ActionButton(Button button, Func<Task> execute) =>
        button.Bind(Control.IsEnabledProperty, Model, nameof(Model.IsIdle)).OnClick(async (_, _) =>
        {
            var service = _service;
            await execute();
            if (View.Visibility != Visibility.Visible || service != _service || !Model.IsIdle) return;
            if (_library.View.Visibility == Visibility.Visible)
            {
                // 登录卡片已收起，从页头继续 Tab 即可进入当前服务。
                _moreServices.Focus(FocusState.Programmatic);
                return;
            }
            if (button.Focus(FocusState.Programmatic)) return;
            if (Model.ShowLocalActions) _primary.Focus(FocusState.Programmatic);
            else _webLink.Focus(FocusState.Programmatic);
        });
}
