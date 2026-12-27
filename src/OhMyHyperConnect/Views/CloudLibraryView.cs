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
    private readonly SelectorBar _noteSections = new SelectorBar
    {
        Items = { new SelectorBarItem { Text = "笔记" }, new SelectorBarItem { Text = "待办" } },
        Visibility = Visibility.Collapsed
    }.Named("笔记和待办");
    private readonly TextBlock _album = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Grid _albumHeader;
    private readonly Grid _results = new();
    private readonly CloudMediaBar _media;
    private CloudNoteReader? _notes;
    private CloudTodoList? _todos;
    private CloudService _section;
    private bool _updating;

    internal Grid View { get; }
    internal StackPanel Actions { get; }

    internal CloudLibraryView(CloudLibraryViewModel model)
    {
        _model = model;
        _media = new CloudMediaBar(model);
        _albumHeader = Columns(8, [Auto, Star], IconButton("\uE72B", "返回相册列表", (_, _) => ApplyFilter()),
            _album.Centered());
        _albumHeader.Visibility = Visibility.Collapsed;
        _filter.SelectionChanged += (_, _) =>
        {
            if (!_updating) ApplyFilter();
        };
        _noteSections.SelectionChanged += (_, _) =>
        {
            if (_updating || _section != CloudService.Notes || _noteSections.SelectedItem == null) return;
            var selected = _noteSections.SelectedItem == _noteSections.Items[1] ? CloudService.Todos : CloudService.Notes;
            _model.Select(_model.Library, selected);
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
        var returnToPage = new Button { Visibility = Visibility.Collapsed }
            .OnClick((_, _) => model.ReturnToOriginalPage())
            .Bind(Control.IsEnabledProperty, model, nameof(model.IsIdle));
        var noteSearch = NoteSearch();
        Actions = Inline(6, noteSearch, new ProgressRing { Width = 18, Height = 18 }
            .Bind(ProgressRing.IsActiveProperty, model, nameof(model.IsBusy))
            .VisibleWhen(model, nameof(model.IsBusy)), refresh, cancel);
        var tools = Columns(8, [Star, Auto], new Grid { Children = { _filter, _albumHeader, _noteSections } },
            new Grid { Children = { pages, returnToPage } });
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
        var status = Page(Stack(4, message, error, summary, access, _media.View));
        status.Padding = new Thickness(0);
        _results.Bind(UIElement.IsHitTestVisibleProperty, model, nameof(model.IsIdle));
        View = Rows([Auto, Auto, Star], tools, status, _results);
        View.RowSpacing = 8;
        View.Padding = new Thickness(0, 0, 0, 16);
        // 小窗口同时显示保护提示、查找范围和保存结果时，仍给下方媒体列表留出滚动空间。
        var searchIcon = Glyph("\uE721", 16);
        View.SizeChanged += (_, args) =>
        {
            SizeStatus();
            noteSearch.Content = args.NewSize.Width < 390 ? searchIcon : "跨页查找";
        };
        // 换掉已绑定的封面、小图和本页解码缓存，保留同一原始列表的选择。
        model.GalleryPreviewsExpired += () => ShowItems(preserveSelection: true);
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.Service)) web.NavigateUri = CloudPage.WebAddress(model.Service);
            if (args.PropertyName is nameof(model.Service) or nameof(model.Page))
            {
                noteSearch.Visibility = model.Service == CloudService.Notes
                    ? Visibility.Visible : Visibility.Collapsed;
                noteSearch.Flyout?.Hide();
            }
            if (args.PropertyName == nameof(model.Page))
            {
                var results = model.PageSearch != null;
                returnToPage.Visibility = results ? Visibility.Visible : Visibility.Collapsed;
                returnToPage.Content = $"返回{model.PageNumber}";
                var label = results ? "重新跨页查找" : "刷新";
                refresh.Tip(label).Named(label);
                SizeStatus();
                ShowItems();
            }
            if (args.PropertyName == nameof(model.Note)) _notes?.ShowNote();
            if (args.PropertyName == nameof(model.IsSearchingPages))
            {
                // 后续页可能包含先前笔记的撤权记录，完成复核后再展示列表。
                _results.Visibility = model.IsSearchingPages && model.Service == CloudService.Notes
                    ? Visibility.Collapsed : Visibility.Visible;
            }
            if (args.PropertyName == nameof(model.IsBusy) && model.IsIdle) _notes?.ResumeSelection();
            if (args.PropertyName == nameof(model.IsSearchingPages) ||
                args.PropertyName == nameof(model.SavingMedia) && model.SavingMedia is null or { Bytes: 0 })
            {
                var label = model.IsSearchingPages ? "取消跨页查找" : model.SavingMedia == null ? "取消" : "取消保存原件";
                cancel.Tip(label).Named(label);
            }
            if (args.PropertyName == nameof(model.IsError))
                error.ActionButton = model.IsError && model.Service == CloudService.Notes
                    ? new Button { Content = "重试" }.OnClick((_, _) => model.RetryNotes()) : null;
        };

        void SizeStatus() => status.MaxHeight = model.PageSearchScope == null
            ? double.PositiveInfinity : Math.Max(80, View.ActualHeight - 160);
    }

    private Button NoteSearch()
    {
        var options = new Flyout();
        var button = new Button { Content = "跨页查找", Flyout = options, Visibility = Visibility.Collapsed }
            .Named("跨页查找笔记").Tip("按标题、摘要和修改日期查找全部笔记")
            .Bind(Control.IsEnabledProperty, _model, nameof(_model.IsIdle));
        options.Opening += (_, _) =>
        {
            var page = _model.Page;
            var query = _model.PageSearch?.Query ?? new CloudLibraryQuery(_model.NoteOptions.Query.Trim());
            var filter = new CloudMediaFilter(query);
            options.Content = filter.Editor(CloudService.Notes, _model.PageSearch != null,
                _model.PageSearchScope, button.XamlRoot.Size.Height, selected =>
                {
                    options.Hide();
                    if (_model.Service == CloudService.Notes && ReferenceEquals(_model.Page, page))
                        _model.SearchPages(selected.Query);
                });
        };
        options.Closed += (_, _) => options.Content = null;
        return button;
    }

    internal void Select(CloudLibrary? library, CloudService section)
    {
        if (_section == section && _model.Library == library) return;
        _section = section;
        _todos = null;
        _updating = true;
        _filter.SelectedIndex = 0;
        _noteSections.Visibility = section == CloudService.Notes ? Visibility.Visible : Visibility.Collapsed;
        _noteSections.SelectedItem = _noteSections.Items[0];
        _updating = false;
        ShowAlbum(null);
        _model.Select(library, section);
    }

    internal Task CloseAsync() => _model.CloseAsync();

    private void ShowAlbum(CloudServiceItem? album)
    {
        _media.Album = album;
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

    private void ShowItems(bool preserveSelection = false)
    {
        var selection = preserveSelection || _model.RefreshingGalleryAccess ? _media.CaptureGallerySelection() : null;
        _notes = null;
        _media.SetList(null);
        _results.Children.Clear();
        if (_model.Page is not { } page || _model.Library is not { } library) return;
        if (page.Items.Count == 0 && _model.PageSearchScope == null) return;
        var service = _model.Service;
        if (service == CloudService.Todos)
        {
            _todos ??= new CloudTodoList();
            _results.Children.Add(_todos.Create(page));
            return;
        }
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
            // 跨页结果只为近期显示的网格项保留已解码的小图。
            var thumbnails = new ThumbnailCache();
            ItemList.Populate(grid, page.Items, item => Tile(library, page, item, service, thumbnails, token));
            list = grid;
        }
        else
        {
            list = ItemList.Create(page.Items, "录音", RecordingRow);
        }
        list.IsItemClickEnabled = true;
        list.ItemClick += (sender, args) =>
        {
            if (token.IsCancellationRequested || !ReferenceEquals(_model.Page, page) || _model.IsBusy ||
                sender is not ListViewBase { SelectionMode: ListViewSelectionMode.None } ||
                args.ClickedItem is not CloudServiceItem item) return;
            if (service == CloudService.Albums)
            {
                ShowAlbum(item);
                _model.Select(library, CloudService.Gallery, item.Id);
            }
            else if (service == CloudService.Gallery)
                _model.Open(item, list.Items.OfType<CloudServiceItem>().ToArray());
            else _model.Open(item);
        };
        _media.SetList(list);
        _media.RestoreGallerySelection(selection);
        _results.Children.Add(service == CloudService.Gallery && list is GridView gallery
            ? new CloudGalleryTimeline(gallery, _model).View
            : list);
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
        var description = Detail(RecordingDescription(item));
        description.MaxLines = 1;
        description.TextTrimming = TextTrimming.CharacterEllipsis;
        description.Visibility = description.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var info = Stack(3, name, description, Detail(Metadata(item)));
        var row = Columns(14, [Auto, Star, Auto], Glyph("\uE720", 20), info, Glyph("\uE76C", 12));
        row.Padding = new Thickness(10, 6, 10, 6);
        return row.Named(item.Name);
    }

    internal static string RecordingDescription(CloudServiceItem item)
    {
        var label = item.Description ?? item.Recording?.KindName ?? "";
        return item.Recording?.Source is { } source ? $"{source} · {label}" : label;
    }

    internal static string Metadata(CloudServiceItem item, bool detailed = false)
    {
        var time = item.Modified?.ToLocalTime().ToString("yyyy/M/d HH:mm");
        if (item.Recording?.RecordedAt is { } start)
        {
            var recorded = $"录制于 {start.ToLocalTime():yyyy/M/d HH:mm}";
            time = detailed && time != null ? $"{recorded} · 云端修改于 {time}" : recorded;
        }
        else if (item.Recording != null && time != null) time = $"云端修改于 {time}";
        var size = item.Size is long bytes ? FileItem.FormatSize(bytes) : null;
        return string.Join(" · ", new[] { time, size }.Where(value => value != null));
    }

    private sealed class ThumbnailCache
    {
        private readonly Dictionary<CloudServiceItem, BitmapImage> _images = new(ReferenceEqualityComparer.Instance);
        private readonly Queue<CloudServiceItem> _order = new();

        internal BitmapImage? Get(CloudServiceItem item) => _images.GetValueOrDefault(item);

        internal void Add(CloudServiceItem item, BitmapImage image)
        {
            if (!_images.TryAdd(item, image)) return;
            _order.Enqueue(item);
            if (_order.Count > 48) _images.Remove(_order.Dequeue());
        }
    }

    private FrameworkElement Tile(CloudLibrary library, CloudServicePage page, CloudServiceItem item,
        CloudService service, ThumbnailCache thumbnails, CancellationToken token)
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
            if (thumbnails.Get(item) is { } cached)
            {
                image.Source = cached;
                icon.Visibility = Visibility.Collapsed;
                return;
            }
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            loading = request;
            var version = library.GetVerificationVersion(service);
            try
            {
                var bytes = await library.GetThumbnailAsync(item, false, request.Token);
                if (bytes == null) return;
                var source = await DecodeAsync(bytes, 400, request.Token);
                if (!request.IsCancellationRequested && ReferenceEquals(_model.Page, page) &&
                    version == library.GetVerificationVersion(service))
                {
                    thumbnails.Add(item, source);
                    image.Source = source;
                    icon.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception error) when (error is CloudVerificationRequiredException or CloudContentIntegrityException)
            {
                if (request.IsCancellationRequested) return;
                icon.Glyph = "\uE72E";
                _model.ReportProtectedThumbnail(page, version, error);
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
        var metadata = Metadata(item);
        var label = metadata.Length == 0 ? item.Name : $"{item.Name} · {metadata}";
        var tile = Stack(6, preview, line).Named(label).Tip(label);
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
