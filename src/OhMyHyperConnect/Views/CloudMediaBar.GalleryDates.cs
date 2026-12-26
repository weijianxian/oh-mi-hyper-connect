using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class CloudMediaBar
{
    private readonly Flyout _dateOptions = new();
    private readonly Button _galleryDates = new Button { Content = "日期直达" }
        .Named("按云端日期直达").Tip("按云端日期直达（东八区）");
    private CancellationTokenSource? _dateRequest;

    private Button CreateGalleryDatesButton()
    {
        var icon = Glyph("\uE787", 16);
        _galleryDates.Flyout = _dateOptions;
        _galleryDates.Loaded += (_, _) =>
        {
            Resize();
            View.SizeChanged += SizeChanged;
        };
        _galleryDates.Unloaded += (_, _) => View.SizeChanged -= SizeChanged;
        _dateOptions.Opening += async (_, _) => await ShowGalleryDatesAsync();
        _dateOptions.Closing += (_, _) => CancelGalleryDates();
        _dateOptions.Closed += (_, _) => _dateOptions.Content = null;
        return _galleryDates;

        void SizeChanged(object sender, SizeChangedEventArgs args) => Resize();
        void Resize() => _galleryDates.Content = View.ActualWidth < 600 ? icon : "日期直达";
    }

    private void CancelGalleryDates()
    {
        var request = _dateRequest;
        _dateRequest = null;
        request?.Cancel();
    }

    private async Task ShowGalleryDatesAsync()
    {
        if (!_model.SupportsGalleryDates || _model.IsBusy || _list == null) return;
        var page = _model.Page;
        var view = _model.ViewToken;
        var size = View.XamlRoot.Size;
        var status = Detail("正在获取云端日期…").Live();
        var content = Stack(8, Heading($"日期直达 · {_model.GalleryScope}"), status);
        content.Width = Math.Clamp(size.Width - 96, 192, 288);
        _dateOptions.Content = content;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(view);
        _dateRequest = request;
        try
        {
            var result = await _model.GetGalleryTimelineAsync(request.Token);
            if (request.IsCancellationRequested || _dateRequest != request || !Current()) return;
            status.Text = result.Message ?? $"东八区 · 云端共 {result.Days.Count} 天";
            if (result.Days.Count == 0) return;

            var days = result.Days;
            var dates = ItemList.Create(days, "选择云端日期", static day =>
            {
                var title = day.Date.ToString("yyyy/M/d");
                return Columns(8, [Star, Auto], new TextBlock { Text = title }.Centered(),
                    Detail($"{day.Count} 项").Centered()).Named($"{title}，云端 {day.Count} 项");
            }, Math.Clamp(size.Height - 224, 88, 352));
            dates.IsItemClickEnabled = true;
            dates.ItemClick += (_, args) =>
            {
                if (!Current() || !_dateOptions.IsOpen || args.ClickedItem is not CloudGalleryDay selected ||
                    !days.Any(day => ReferenceEquals(day, selected))) return;
                _dateOptions.Hide();
                _model.SearchGalleryDay(selected);
            };

            var years = days.Select(day => day.Date.Year).Distinct().ToArray();
            if (years.Length > 1)
            {
                var year = new ComboBox
                {
                    ItemsSource = years.Select(value => $"{value} 年").Prepend("全部年份").ToArray(),
                    SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
                }.Named("按年份筛选云端日期");
                year.SelectionChanged += (_, _) =>
                {
                    var index = year.SelectedIndex;
                    if (!Current() || index < 0 || index > years.Length) return;
                    days = index == 0 ? result.Days :
                        result.Days.Where(day => day.Date.Year == years[index - 1]).ToArray();
                    dates.ItemsSource = days;
                };
                content.Children.Add(year);
            }
            content.Children.Add(dates);
        }
        finally
        {
            if (_dateRequest == request) _dateRequest = null;
        }

        bool Current() => !view.IsCancellationRequested && ReferenceEquals(_model.Page, page) &&
            ReferenceEquals(_dateOptions.Content, content) && _model.IsIdle;
    }
}
