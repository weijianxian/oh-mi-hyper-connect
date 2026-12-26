using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Dialogs;

internal sealed partial class CloudTrashDialog : ContentDialog, IAsyncDisposable
{
    private readonly CloudBridge _bridge;
    private readonly CancellationToken _lifetime;
    private readonly Button _refresh = new() { Content = "刷新" };
    private readonly TextBlock _status = Detail().Live();
    private readonly ProgressBar _progress = new() { Visibility = Visibility.Collapsed };
    private readonly ListView _list = ItemList.Create<CloudTrashItem>([], "最近删除的项目", ItemRow, 360);
    private readonly HyperlinkButton _web = CloudPage.CreateWebLink();
    private CloudTrashSource _source;
    private CloudTrashPage? _page;
    private CancellationTokenSource? _request;
    private Task _reading = Task.CompletedTask;
    private bool _open;

    internal static async Task OpenAsync(CloudBridge bridge, CloudTrashSource initialSource,
        Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> showDialog, CancellationToken token)
    {
        var library = bridge.Library;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(token, library?.Lifetime ?? default);
        await using var dialog = new CloudTrashDialog(bridge, initialSource, library != null, scope.Token);
        var dispatcher = dialog.DispatcherQueue;
        bridge.ItemAccessChanged += AccessChanged;
        try { await showDialog(dialog, scope.Token); }
        catch (OperationCanceledException) when (scope.IsCancellationRequested) { }
        finally { bridge.ItemAccessChanged -= AccessChanged; }

        void AccessChanged()
        {
            if (bridge.Status.IsRootProtected) dispatcher.TryEnqueue(dialog.ShowRootProtection);
        }
    }

    private CloudTrashDialog(CloudBridge bridge, CloudTrashSource initialSource, bool signedIn, CancellationToken lifetime)
    {
        _bridge = bridge;
        _source = initialSource;
        _lifetime = lifetime;
        Style = Ui.Style("DefaultContentDialogStyle");
        Title = "最近删除";
        CloseButtonText = "关闭";
        _web.NavigateUri = WebAddress(initialSource);
        if (!signedIn || !bridge.SupportsTrash)
        {
            _status.Text = signedIn ? "当前云服务暂不支持查看最近删除的项目。" : "请先在云盘页扫码登录小米云服务。";
            Content = Stack(8, _status, _web);
            return;
        }

        var sources = new SelectorBar
        {
            Items =
            {
                new SelectorBarItem { Text = "云盘", Tag = CloudTrashSource.Drive },
                new SelectorBarItem { Text = "相册", Tag = CloudTrashSource.Gallery },
                new SelectorBarItem { Text = "录音", Tag = CloudTrashSource.Recordings }
            }
        }.Named("选择云服务");
        sources.SelectedItem = sources.Items.First(item => Equals(item.Tag, initialSource));
        sources.SelectionChanged += (_, _) =>
        {
            if (sources.SelectedItem?.Tag is not CloudTrashSource source || _source == source) return;
            _source = source;
            _web.NavigateUri = WebAddress(source);
            StartRead(null);
        };
        _refresh.Click += (_, _) =>
        {
            if (_request == null) StartRead(null);
            else
            {
                _refresh.IsEnabled = false;
                _status.Text = "正在取消…";
                _request.Cancel();
            }
        };
        PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (_request == null && _page is { HasMore: true }) StartRead(_page);
        };
        _web.Visibility = _list.Visibility = Visibility.Collapsed;
        var header = Columns(8, [Star, Auto], sources, _refresh.Centered());
        var content = Rows([Auto, Star, Auto], Stack(8, header, _status, _progress), _list, _web);
        content.RowSpacing = 8;
        Content = content;
        Opened += (_, _) =>
        {
            _open = true;
            StartRead(null);
        };
        Closing += (_, _) => Stop();
    }

    private static Uri WebAddress(CloudTrashSource source) => source switch
    {
        CloudTrashSource.Gallery => new Uri("https://i.mi.com/gallery/trash?header=true"),
        CloudTrashSource.Recordings => CloudPage.WebAddress(CloudService.Recordings),
        _ => CloudPage.WebAddress(null)
    };

    private static FrameworkElement ItemRow(CloudTrashItem item)
    {
        var name = Heading(item.Name).Tip(item.Name);
        name.MaxLines = 2;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var detail = FileItem.FormatSize(item.Size);
        if (item.IsGalleryVideo is { } video) detail += video ? " · 视频" : " · 照片";
        if (item.RecordingDescription is { } description) detail += $" · {description}";
        if (item.ModifiedAt is { } modified) detail += $" · 修改于 {modified.ToLocalTime():yyyy/M/d HH:mm}";
        if (item.DeletedAt is { } deleted) detail += $" · 删除于 {deleted.ToLocalTime():yyyy/M/d HH:mm}";
        return Stack(4, name, Detail(detail));
    }

    private void StartRead(CloudTrashPage? previous)
    {
        if (!_open || _lifetime.IsCancellationRequested) return;
        _request?.Cancel();
        _request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        ClearPage();
        _web.Visibility = Visibility.Collapsed;
        _refresh.Content = "取消";
        _refresh.IsEnabled = true;
        _progress.IsIndeterminate = true;
        _progress.Visibility = Visibility.Visible;
        _status.Text = previous == null ? "正在读取最近删除的项目…" : $"正在读取第 {previous.Number + 1} 页…";
        _reading = ReadAsync(_reading, _source, previous, _request);
    }

    private async Task ReadAsync(Task pending, CloudTrashSource source, CloudTrashPage? previous,
        CancellationTokenSource request)
    {
        using (request)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token))
        {
            try
            {
                // 切换服务时先等旧读取退出，快速切换中已撤销的请求不会进入网桥。
                await pending;
                request.Token.ThrowIfCancellationRequested();
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                var page = await _bridge.ListTrashAsync(source, previous, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                if (!IsCurrent()) return;
                if (source == CloudTrashSource.Drive && _bridge.Status.IsRootProtected) ShowRootProtection();
                else ShowPage(page);
            }
            catch (Exception error)
            {
                if (!IsCurrent()) return;
                if (source == CloudTrashSource.Drive && _bridge.Status.IsRootProtected)
                {
                    ShowRootProtection();
                    return;
                }
                var cancelled = error is OperationCanceledException &&
                    (request.IsCancellationRequested || !timeout.IsCancellationRequested);
                var message = cancelled ? "已取消读取。" : ErrorMessage(error);
                if (previous != null && error is (TimeoutException or OperationCanceledException or HttpRequestException))
                {
                    ShowPage(previous);
                    message += $"仍显示第 {previous.Number} 页。";
                }
                _status.Text = message;
                if (!cancelled) _web.Visibility = Visibility.Visible;
            }
            finally
            {
                if (ReferenceEquals(_request, request))
                {
                    _request = null;
                    _progress.IsIndeterminate = false;
                    _progress.Visibility = Visibility.Collapsed;
                    _refresh.Content = "刷新";
                    _refresh.IsEnabled = true;
                }
            }
        }

        bool IsCurrent() => _open && !_lifetime.IsCancellationRequested && ReferenceEquals(_request, request);
    }

    private void ShowPage(CloudTrashPage page)
    {
        _page = page;
        _list.ItemsSource = page.Items;
        _list.Visibility = page.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (page.Items.Count > 0) _list.ScrollIntoView(page.Items[0]);
        PrimaryButtonText = page.HasMore ? "下一页" : string.Empty;
        var gallery = page.Source == CloudTrashSource.Gallery;
        var summary = gallery ? $"仅显示首批（最多 {ICloudTrash.GalleryBatchLimit} 项）" : $"第 {page.Number} 页";
        summary += page.Items.Count == 0 ? " · 暂无可显示的项目" : $" · 可查看 {page.Items.Count} 项";
        if (page.RestrictedCount > 0) summary += $" · {page.RestrictedCount} 项访问受限";
        if (page.InvalidCount > 0) summary += $" · {page.InvalidCount} 条记录无法识别";
        if (page.IsTruncated) summary += gallery ? "。其余项目请在网页版查看。" : "。无法继续翻页，请在网页版查看其余项目。";
        if (page.RestrictedCount + page.InvalidCount > 0 || page.IsTruncated) _web.Visibility = Visibility.Visible;
        _status.Text = summary;
    }

    private static string ErrorMessage(Exception error) => error switch
    {
        CloudLoginRequiredException => "云服务授权已失效，请重新扫码登录。",
        CloudItemAccessException => "无法确认当前列表的访问权限，请刷新或在网页版查看。",
        CloudEncryptionException => "最近删除的项目受保护或保护状态无法确认，请在网页版查看。",
        CloudGallerySearchException => "相册请求过于频繁，请稍后重试。",
        TimeoutException or OperationCanceledException => "读取超时，请重试。",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => "请求过于频繁，请稍后重试。",
        HttpRequestException { StatusCode: null } => "无法连接小米云服务，请检查网络后重试。",
        CloudRecordingException => error.Message,
        InvalidDataException => "最近删除的列表数据异常，请刷新后重试。",
        _ => "无法读取最近删除的项目，请稍后重试。"
    };

    private void ShowRootProtection()
    {
        if (!_open || _source != CloudTrashSource.Drive || !_bridge.Status.IsRootProtected) return;
        _request?.Cancel();
        ClearPage();
        _status.Text = "云盘根目录受保护，请在云盘页重新检查或在网页版查看。";
        _web.Visibility = Visibility.Visible;
    }

    private void ClearPage()
    {
        _page = null;
        PrimaryButtonText = string.Empty;
        _list.ItemsSource = null;
        _list.Visibility = Visibility.Collapsed;
    }

    private void Stop()
    {
        _open = false;
        _request?.Cancel();
        ClearPage();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await _reading;
    }
}
