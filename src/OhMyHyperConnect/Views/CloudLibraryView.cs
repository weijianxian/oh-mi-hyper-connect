using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class CloudLibraryView
{
    private readonly CloudLibraryViewModel _model;
    private readonly ComboBox _filter = new ComboBox
    {
        Items = { "全部", "视频", "相册" }, SelectedIndex = 0, MinWidth = 108
    }.Named("相册视图");
    private readonly TextBlock _album = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Grid _albumHeader;
    private readonly Grid _results = new();
    private CloudNoteReader? _notes;
    private CloudService _section;
    private bool _updating;

    internal Grid View { get; }
    internal StackPanel Actions { get; }

    internal CloudLibraryView(CloudLibraryViewModel model)
    {
        _model = model;
        _albumHeader = Columns(8, [Auto, Star], IconButton("\uE72B", "返回相册列表", (_, _) => ApplyFilter()),
            _album.Centered());
        _albumHeader.Visibility = Visibility.Collapsed;
        _filter.SelectionChanged += (_, _) =>
        {
            if (!_updating) ApplyFilter();
        };
        var refresh = IconButton("\uE72C", "刷新", (_, _) => model.Refresh())
            .VisibleWhen(model, nameof(model.IsIdle));
        var cancel = IconButton("\uE711", "取消", (_, _) => model.Cancel())
            .VisibleWhen(model, nameof(model.IsBusy));
        var pages = Inline(6,
            IconButton("\uE76B", "上一页", (_, _) => model.Previous())
                .Bind(Control.IsEnabledProperty, model, nameof(model.CanGoBack)),
            Detail().Live().Bind(TextBlock.TextProperty, model, nameof(model.PageNumber)),
            IconButton("\uE76C", "下一页", (_, _) => model.Next())
                .Bind(Control.IsEnabledProperty, model, nameof(model.CanGoForward)))
            .VisibleWhen(model, nameof(model.ShowPages));
        Actions = Inline(6, new ProgressRing { Width = 18, Height = 18 }
            .Bind(ProgressRing.IsActiveProperty, model, nameof(model.IsBusy))
            .VisibleWhen(model, nameof(model.IsBusy)), refresh, cancel);
        var tools = Columns(8, [Star, Auto], new Grid { Children = { _filter, _albumHeader } }, pages);
        _filter.HorizontalAlignment = HorizontalAlignment.Left;
        var message = Detail().Live().Bind(TextBlock.TextProperty, model, nameof(model.Message))
            .VisibleWhen(model, nameof(model.ShowMessage));
        message.IsTextSelectionEnabled = true;
        var error = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error }
            .Bind(InfoBar.MessageProperty, model, nameof(model.Message))
            .Bind(InfoBar.IsOpenProperty, model, nameof(model.IsError))
            .VisibleWhen(model, nameof(model.IsError));
        var verify = new Button { Content = "验证设备" }
            .OnClick((_, _) => model.VerifyDevice())
            .Bind(Control.IsEnabledProperty, model, nameof(model.IsIdle))
            .VisibleWhen(model, nameof(model.ShowVerification));
        var web = CloudPage.CreateWebLink(model.Service);
        var access = Inline(8, verify, web).VisibleWhen(model, nameof(model.ShowWebLink));
        var summary = Detail().Live().Bind(TextBlock.TextProperty, model, nameof(model.ProtectionSummary))
            .VisibleWhen(model, nameof(model.ShowProtectionSummary));
        var status = Stack(4, message, error, summary, access);
        _results.Bind(UIElement.IsHitTestVisibleProperty, model, nameof(model.IsIdle));
        View = Rows([Auto, Auto, Star], tools, status, _results);
        View.RowSpacing = 8;
        View.Padding = new Thickness(0, 0, 0, 16);
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.Service)) web.NavigateUri = CloudPage.WebAddress(model.Service);
            if (args.PropertyName == nameof(model.Page)) ShowItems();
            if (args.PropertyName == nameof(model.Note)) _notes?.ShowNote();
            if (args.PropertyName == nameof(model.IsError))
                error.ActionButton = model.IsError && model.Service == CloudService.Notes
                    ? new Button { Content = "重试" }.OnClick((_, _) => model.RetryNotes()) : null;
        };
    }

    internal void Select(CloudLibrary? library, CloudService section)
    {
        if (_section == section && _model.Library == library) return;
        _section = section;
        _updating = true;
        _filter.SelectedIndex = 0;
        _updating = false;
        ShowAlbum(null);
        _model.Select(library, section);
    }

    internal Task CloseAsync() => _model.CloseAsync();

    private void ShowAlbum(CloudServiceItem? album)
    {
        _filter.Visibility = _section == CloudService.Gallery && album == null
            ? Visibility.Visible : Visibility.Collapsed;
        _albumHeader.Visibility = album != null ? Visibility.Visible : Visibility.Collapsed;
        _album.Text = album?.Name ?? "";
        ToolTipService.SetToolTip(_album, album?.Name);
    }

    private void ApplyFilter()
    {
        if (_section != CloudService.Gallery) return;
        ShowAlbum(null);
        var service = _filter.SelectedIndex == 2 ? CloudService.Albums : CloudService.Gallery;
        _model.Select(_model.Library, service, _filter.SelectedIndex == 1 ? "videos" : null);
    }

    private static Button IconButton(string icon, string label, RoutedEventHandler handler) =>
        new Button { Content = Glyph(icon, 16), Style = Style("SubtleButtonStyle") }
            .Tip(label).Named(label).OnClick(handler);

    private void ShowItems()
    {
        _notes = null;
        _results.Children.Clear();
        if (_model.Page is not { Items.Count: > 0 } page || _model.Library is not { } library) return;
        var service = _model.Service;
        if (service == CloudService.Notes)
        {
            _notes = new CloudNoteReader(_model, page);
            _results.Children.Add(_notes.View);
            return;
        }
        var token = _model.ViewToken;
        ListViewBase list;
        if (service is CloudService.Gallery or CloudService.Albums)
        {
            var grid = new GridView { SelectionMode = ListViewSelectionMode.None };
            grid.Named(service == CloudService.Albums ? "相册" : "照片和视频");
            grid.Loaded += (_, _) => SizeGallery(grid);
            grid.SizeChanged += (_, _) => SizeGallery(grid);
            // 网格重排或回收时复用当前页已解码的图片。翻页后随旧网格释放。
            var thumbnails = new Dictionary<CloudServiceItem, BitmapImage>(ReferenceEqualityComparer.Instance);
            ItemList.Populate(grid, page.Items, item => Tile(library, item, service, thumbnails, token));
            list = grid;
        }
        else
        {
            list = ItemList.Create(page.Items, "录音", RecordingRow);
        }
        list.IsItemClickEnabled = true;
        list.ItemClick += (_, args) =>
        {
            if (token.IsCancellationRequested || _model.Page != page || _model.IsBusy ||
                args.ClickedItem is not CloudServiceItem item) return;
            if (service == CloudService.Albums)
            {
                ShowAlbum(item);
                _model.Select(library, CloudService.Gallery, item.Id);
            }
            else _model.Open(item);
        };
        _results.Children.Add(list);
    }

    private static void SizeGallery(GridView grid)
    {
        if (grid.ItemsPanelRoot is not ItemsWrapGrid layout || grid.ActualWidth <= 0) return;
        var width = Math.Max(1, grid.ActualWidth - 20);
        var columns = Math.Max(1, (int)(width / 148));
        layout.ItemWidth = Math.Floor(width / columns);
        layout.ItemHeight = 162;
    }

    private static FrameworkElement RecordingRow(CloudServiceItem item)
    {
        var name = new TextBlock { Text = item.Name, TextTrimming = TextTrimming.CharacterEllipsis }.Tip(item.Name);
        var description = Detail(item.Description ?? "");
        description.MaxLines = 1;
        description.TextTrimming = TextTrimming.CharacterEllipsis;
        description.Visibility = string.IsNullOrEmpty(item.Description) ? Visibility.Collapsed : Visibility.Visible;
        var info = Stack(3, name, description, Detail(Metadata(item)));
        var row = Columns(14, [Auto, Star, Auto], Glyph("\uE720", 20), info, Glyph("\uE76C", 12));
        row.Padding = new Thickness(10, 6, 10, 6);
        return row.Named(item.Name);
    }

    internal static string Metadata(CloudServiceItem item)
    {
        var time = item.Modified?.ToLocalTime().ToString("yyyy/M/d HH:mm");
        var size = item.Size is long bytes ? FileItem.FormatSize(bytes) : null;
        return string.Join(" · ", new[] { time, size }.Where(value => value != null));
    }

    private static FrameworkElement Tile(CloudLibrary library, CloudServiceItem item, CloudService service,
        Dictionary<CloudServiceItem, BitmapImage> thumbnails, CancellationToken token)
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        var icon = Glyph(service == CloudService.Albums ? "\uE8B7" : "\uEB9F", 24);
        var preview = new Grid { Height = 116, CornerRadius = new CornerRadius(5), Children = { icon, image } }
            .Themed(static grid => grid.Background = Brush("CardBackgroundFillColorDefaultBrush"));
        if (item.IsVideo)
        {
            preview.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4), Padding = new Thickness(6), Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Background = new SolidColorBrush(Colors.Black) { Opacity = 0.75 },
                Child = new FontIcon { Glyph = "\uE768", FontSize = 12, Foreground = new SolidColorBrush(Colors.White) }
            });
        }
        CancellationTokenSource? loading = null;
        image.Loaded += async (_, _) =>
        {
            if (token.IsCancellationRequested || image.Source != null || loading != null) return;
            if (thumbnails.TryGetValue(item, out var cached))
            {
                image.Source = cached;
                icon.Visibility = Visibility.Collapsed;
                return;
            }
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            loading = request;
            try
            {
                var bytes = await library.GetThumbnailAsync(item, false, request.Token);
                if (bytes == null) return;
                var source = await DecodeAsync(bytes, 400, request.Token);
                if (!request.IsCancellationRequested)
                {
                    thumbnails[item] = source;
                    image.Source = source;
                    icon.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception)
            {
                // 缩略图链接可能先于列表过期。保留占位图标，原件仍可单独请求。
            }
            finally
            {
                if (loading == request) loading = null;
            }
        };
        image.Unloaded += (_, _) =>
        {
            loading?.Cancel();
            loading = null;
        };
        var name = new TextBlock { Text = item.Name, TextTrimming = TextTrimming.CharacterEllipsis };
        var line = Columns(6, [Star, Auto], name, Detail(item.Description ?? "").Centered());
        var tile = Stack(6, preview, line).Named(item.Name).Tip(item.Name);
        tile.Margin = new Thickness(4, 0, 4, 0);
        return tile;
    }

    internal static async Task<BitmapImage> DecodeAsync(byte[] data, int width, CancellationToken token)
    {
        using var stream = new MemoryStream(data, writable: false).AsRandomAccessStream();
        var image = new BitmapImage { DecodePixelWidth = width };
        await image.SetSourceAsync(stream).AsTask(token);
        return image;
    }
}
