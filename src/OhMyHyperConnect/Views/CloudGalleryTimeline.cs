using System.Collections;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

/// <summary>按当前筛选结果建立日期索引，照片和视频仍由原网格显示和选择。</summary>
internal sealed class CloudGalleryTimeline
{
    private sealed record Day(DateTime? Date, int Count, int FirstIndex)
    {
        internal string Title => Date?.ToString("yyyy/M/d") ?? "日期未知";
        public override string ToString() => $"{Title} · {Count} 项";
    }

    private readonly GridView _gallery;
    private readonly CloudLibraryViewModel _model;
    private readonly CloudLibraryQuery _query;
    private readonly CloudServicePage? _page;
    private readonly CancellationToken _token;
    private readonly ListView _dates;
    private readonly Grid _sidebar;
    private readonly Flyout _flyout = new();
    private readonly DropDownButton _open;
    private readonly TextBlock _single = Detail();
    private Day[] _days = [];
    private Day? _pending;
    private long? _sourceCallback;

    internal Grid View { get; }
    private bool IsCurrent => !_token.IsCancellationRequested && ReferenceEquals(_model.Page, _page);

    internal CloudGalleryTimeline(GridView gallery, CloudLibraryViewModel model)
    {
        _gallery = gallery;
        _model = model;
        _query = model.PageSearch?.Query ?? new CloudLibraryQuery();
        _page = model.Page;
        _token = model.ViewToken;
        _dates = CreateDates();
        var label = _query.UseGalleryDates ? "按日期定位（东八区）" : "按日期定位";
        _sidebar = Rows([Auto, Star], Detail(label), _dates);
        _sidebar.Width = 176;
        _sidebar.Margin = new Thickness(8, 0, 0, 0);
        _sidebar.RowSpacing = 4;
        _open = new DropDownButton { Content = label, Flyout = _flyout, Margin = new Thickness(0, 0, 0, 4) }
            .Bind(Control.IsEnabledProperty, model, nameof(model.IsIdle));
        _single.Margin = new Thickness(4, 0, 0, 4);
        _single.Visibility = Visibility.Collapsed;
        var header = new Grid { Children = { _open, _single } };
        View = Columns(0, [Star, Auto], Rows([Auto, Star], header, gallery), _sidebar);
        View.SizeChanged += (_, _) => Resize();
        View.Loaded += (_, _) =>
        {
            _sourceCallback ??= gallery.RegisterPropertyChangedCallback(ItemsControl.ItemsSourceProperty,
                (_, _) => Rebuild());
            Rebuild();
        };
        View.Unloaded += (_, _) =>
        {
            if (_sourceCallback is { } callback)
                gallery.UnregisterPropertyChangedCallback(ItemsControl.ItemsSourceProperty, callback);
            _sourceCallback = null;
            SetDays([]);
        };
        _flyout.Opening += (_, _) =>
        {
            var size = View.XamlRoot.Size;
            var list = CreateDates();
            list.Width = Math.Clamp(size.Width - 96, 144, 224);
            list.MaxHeight = Math.Clamp(size.Height - 96, 96, 400);
            _flyout.Content = list;
        };
        _flyout.Closed += (_, _) =>
        {
            _flyout.Content = null;
            // 等弹层归还焦点后再定位，避免焦点被拉回日期按钮。
            var day = _pending;
            _pending = null;
            if (day != null) Jump(day);
        };
        Resize();
    }

    private void Rebuild()
    {
        if (!IsCurrent || _gallery.ItemsSource is not IEnumerable items)
        {
            SetDays([]);
            return;
        }
        // 名称、大小排序可能拆散同一天的条目。只合并日期计数，保留网格中的首个位置。
        SetDays(items.Cast<CloudServiceItem>()
            .Select((item, index) => (Date: _query.DateOf(item), Index: index))
            .GroupBy(entry => entry.Date)
            .OrderByDescending(group => group.Key)
            .Select(group => new Day(group.Key, group.Count(), group.First().Index))
            .ToArray());
    }

    private void SetDays(Day[] days)
    {
        _pending = null;
        _flyout.Hide();
        _days = days;
        _dates.ItemsSource = days;
        _single.Text = days.Length == 1 ? days[0].ToString() : "";
        _single.Visibility = days.Length == 1 ? Visibility.Visible : Visibility.Collapsed;
        Resize();
    }

    private void Resize()
    {
        var wide = View.ActualWidth >= 660;
        _sidebar.Visibility = wide && _days.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        _open.Visibility = !wide && _days.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (wide && _flyout.IsOpen) _flyout.Hide();
    }

    private ListView CreateDates()
    {
        var list = ItemList.Create(_days, "按日期定位照片和视频", static day =>
        {
            var title = new TextBlock { Text = day.Title, TextTrimming = TextTrimming.CharacterEllipsis };
            var label = day.ToString();
            return Columns(8, [Star, Auto], title.Centered(), Detail($"{day.Count} 项").Centered())
                .Named(label).Tip(label);
        }).Bind(Control.IsEnabledProperty, _model, nameof(_model.IsIdle));
        list.IsItemClickEnabled = true;
        list.ItemClick += (sender, args) =>
        {
            if (args.ClickedItem is not Day day) return;
            if (ReferenceEquals(sender, _dates)) Jump(day);
            else if (ReferenceEquals(sender, _flyout.Content))
            {
                _pending = day;
                _flyout.Hide();
            }
        };
        return list;
    }

    private void Jump(Day day)
    {
        if (!IsCurrent || _model.IsBusy || !_gallery.IsLoaded) return;
        _gallery.UpdateLayout();
        var index = day.FirstIndex;
        if (!_days.Any(entry => ReferenceEquals(entry, day)) || index >= _gallery.Items.Count ||
            _gallery.Items[index] is not CloudServiceItem first || _query.DateOf(first) != day.Date) return;
        _gallery.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
        _gallery.UpdateLayout();
        // 同一行可以跨日。只聚焦仍对应原条目的容器，不改变多选状态。
        if (_gallery.ContainerFromIndex(index) is GridViewItem tile && ReferenceEquals(tile.DataContext, first))
            tile.Focus(FocusState.Keyboard);
    }
}
