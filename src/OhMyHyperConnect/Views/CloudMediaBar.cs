using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

/// <summary>只对当前列表开启原生多选。筛选、翻页和预览使用普通浏览模式。</summary>
internal sealed partial class CloudMediaBar
{
    private readonly CloudLibraryViewModel _model;
    private readonly Flyout _filters = new();
    private readonly Flyout _searchOptions = new();
    private readonly Flyout _details = new();
    private readonly Button _filter = new() { Content = "筛选和排序" };
    private readonly Button _search = new Button { Content = "跨页查找" }.Named("跨页查找").Tip("跨页查找");
    private readonly FontIcon _searchIcon = Glyph("\uE721", 16);
    private readonly FontIcon _gallerySearchIcon = Glyph("\uE773", 16);
    private readonly TextBlock _scope = SingleLine().Live();
    private readonly TextBlock _incomplete = Detail().Live();
    private readonly Button _select = new() { Content = "多选" };
    private readonly CheckBox _all = new() { Content = "全选本页", IsThreeState = true, MinWidth = 0 };
    private readonly Button _save = new() { Style = Style("AccentButtonStyle") };
    private readonly CheckBox _incremental = new CheckBox { Content = "增量保存", MinWidth = 0 }
        .Tip("核对同名文件及其编号副本，长度和 SHA-1 均一致时跳过。");
    private readonly CheckBox _preserveTime = new CheckBox { MinWidth = 0 }
        .Tip("将本次新保存原件的修改时间设为拍摄或录制时间。");
    private readonly ComboBox _layout = new ComboBox().Named("原件保存布局");
    private readonly TextBlock _count = SingleLine().Live();
    private readonly Grid _browse;
    private readonly StackPanel _selection;
    private readonly ProgressBar _bar = new ProgressBar().Named("保存原件进度");
    private readonly TextBlock _current = SingleLine().Live();
    private readonly TextBlock _bytes = Detail().Centered();
    private readonly StackPanel _progress;
    private readonly TextBlock _summary = Detail().Live();
    private readonly TextBlock _path = SingleLine();
    private readonly Grid _result;
    private ListViewBase? _list;
    private CloudLibraryQuery? _resultQuery;
    private CloudMediaFilter _pageFilter = new();
    private CloudMediaFilter _resultFilter = new();

    private CloudMediaFilter Filter => _model.PageSearch == null ? _pageFilter : _resultFilter;
    private CloudMediaBackupOptions SaveOptions => new(_incremental.IsChecked == true, _preserveTime.IsChecked == true);
    private CloudMediaLayout SaveLayout => _layout.SelectedIndex >= 0
        ? (CloudMediaLayout)_layout.SelectedIndex : CloudMediaLayout.Flat;

    internal StackPanel View { get; }
    internal CloudServiceItem? Album { get; set; }

    internal CloudMediaBar(CloudLibraryViewModel model)
    {
        _model = model;
        _filter.Flyout = _filters;
        _filters.Opening += (_, _) => ShowFilters(_filters, null);
        _filters.Closed += (_, _) => _filters.Content = null;
        _search.Flyout = _searchOptions;
        _searchOptions.Opening += (_, _) => ShowFilters(_searchOptions, model.PageSearchScope);
        _searchOptions.Closed += (_, _) => _searchOptions.Content = null;
        _select.Click += (_, _) =>
        {
            SetSelecting(true);
            _all.Focus(FocusState.Programmatic);
        };
        _statistics.Flyout = _totals;
        _totals.Opening += (_, _) => ShowRecordingTotals();
        _totals.Closed += (_, _) => _totals.Content = null;
        _browse = Columns(8, [Auto, Auto, Star, Auto], _filter,
            Inline(4, _search, CreateGallerySearchButton()), _count, Inline(4, _statistics, _select));
        _browse.SizeChanged += (_, args) => UpdateFilterButton(args.NewSize.Width);

        var exit = new Button { Content = Glyph("\uE711", 14), Style = Style("SubtleButtonStyle") }
            .Tip("退出多选").Named("退出多选").Bind(Control.IsEnabledProperty, model, nameof(model.IsIdle))
            .OnClick((_, _) =>
            {
                SetSelecting(false);
                _select.Focus(FocusState.Programmatic);
            });
        _all.Click += (_, _) => ToggleAll();
        _save.Click += (_, _) =>
        {
            if (_list is not { SelectionMode: ListViewSelectionMode.Multiple } list) return;
            var selected = SelectedItems(list);
            var items = list.Items.OfType<CloudServiceItem>().Where(selected.Contains).ToArray();
            model.SaveMedia(items, SaveOptions, SaveLayout, Album);
        };
        _selection = Stack(2, Columns(6, [Star, Auto, Auto], _all, _save, exit));
        if (model.CanPreviewMedia)
            _selection.Children.Add(Columns(12, [Auto, Star], Detail("保存布局").Centered(), _layout));
        if (model.SaveMediaBackup != null || model.CanPreviewMedia)
            _selection.Children.Add(Columns(12, [Auto, Star], _incremental, _preserveTime));
        _progress = Stack(4, Columns(8, [Star, Auto], _current, _bytes), _bar);
        var details = new Button { Content = "详情", Flyout = _details }.Named("查看原件保存结果");
        _details.Opening += (_, _) => ShowDetails();
        _details.Closed += (_, _) => _details.Content = null;
        _path.IsTextSelectionEnabled = true;
        _result = Columns(8, [Star, Auto], Stack(2, _summary, _path), details.Centered());
        View = Stack(6, _scope, _incomplete, new Grid { Children = { _browse, _selection, _progress } }, _result);
        View.Visibility = _result.Visibility = Visibility.Collapsed;

        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.SavingMedia)) ShowProgress();
            if (args.PropertyName == nameof(model.MediaResult)) ShowResult();
            if (args.PropertyName == nameof(model.IsBusy)) UpdateControls();
        };
    }

    private static TextBlock SingleLine()
    {
        var label = Detail().Centered();
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        return label;
    }

    private static HashSet<CloudServiceItem> SelectedItems(ListViewBase list) =>
        new(list.SelectedItems.OfType<CloudServiceItem>(), ReferenceEqualityComparer.Instance);

    internal sealed record GallerySelection(CancellationToken ViewToken, IReadOnlySet<CloudServiceItem> Items,
        CloudMediaBackupOptions Options, CloudMediaLayout Layout);

    internal GallerySelection? CaptureGallerySelection()
    {
        if (_model.Service != CloudService.Gallery ||
            _list is not { SelectionMode: ListViewSelectionMode.Multiple } list) return null;

        // 旧网格按引用确认勾选，验证后按 CloudServiceItem 的完整记录值匹配。空集合也保留多选模式。
        var selected = SelectedItems(list);
        var items = CloudLibraryViewModel.UniqueGalleryItems(list.Items.OfType<CloudServiceItem>())
            .Where(selected.Contains).ToHashSet();
        return new GallerySelection(_model.ViewToken, items, SaveOptions, SaveLayout);
    }

    internal void RestoreGallerySelection(GallerySelection? selection)
    {
        if (selection == null || selection.ViewToken.IsCancellationRequested || selection.ViewToken != _model.ViewToken ||
            _model.Service != CloudService.Gallery || _list is not { } list) return;

        SetSelecting(true);
        _incremental.IsChecked = selection.Options.Incremental;
        _preserveTime.IsChecked = selection.Options.PreserveTime;
        if (_model.CanPreviewMedia) _layout.SelectedIndex = (int)selection.Layout;
        list.SelectedItems.Clear();
        foreach (var item in CloudLibraryViewModel.UniqueGalleryItems(list.Items.OfType<CloudServiceItem>()))
            if (selection.Items.Contains(item)) list.SelectedItems.Add(item);
        UpdateControls();
    }

    internal void SetList(ListViewBase? list)
    {
        CloseGallerySearch();
        _filters.Hide();
        _searchOptions.Hide();
        _totals.Hide();
        _details.Hide();
        if (_list != null) _list.SelectionChanged -= SelectionChanged;
        _list = list;
        if (list != null) list.SelectionChanged += SelectionChanged;
        _incremental.IsChecked = _preserveTime.IsChecked = false;
        _incremental.Visibility = _model.Library?.SupportsMediaAccessCheck == true
            ? Visibility.Visible : Visibility.Collapsed;
        var recordings = _model.Service == CloudService.Recordings;
        _preserveTime.Content = recordings ? "保留录制时间" : "保留拍摄时间";
        if (_model.CanPreviewMedia)
        {
            _layout.ItemsSource = new[]
            {
                "平铺到所选文件夹", recordings ? "按录制年月" : "按拍摄年月",
                recordings ? "按录音类型" : Album != null ? "按当前相册" : "按媒体类型"
            };
            _layout.SelectedIndex = (int)CloudMediaLayout.Flat;
        }
        if (_model.Page == null) _pageFilter = new CloudMediaFilter();
        // 刷新或验证后沿用同一查询，在结果中设置的二次筛选也跟着保留。
        if (!ReferenceEquals(_resultQuery, _model.PageSearch?.Query))
        {
            _resultQuery = _model.PageSearch?.Query;
            _resultFilter = new CloudMediaFilter(new CloudLibraryQuery(UseCloudTime: _resultQuery?.UseCloudTime == true));
        }
        ShowSearchSummary();
        ApplyFilter();
    }

    private void ShowSearchSummary()
    {
        var search = _model.PageSearch;
        _scope.Visibility = search == null ? Visibility.Collapsed : Visibility.Visible;
        _incomplete.Visibility = search?.StopReason == null ? Visibility.Collapsed : Visibility.Visible;
        _incomplete.Text = search?.StopReason ?? "";
        if (search == null)
        {
            _scope.Text = "";
            ToolTipService.SetToolTip(_scope, null);
            return;
        }
        var query = search.Query;
        var summary = $"{_model.SearchScopeFor(query)} · 已查 {search.Pages} 页";
        if (_model.Service == CloudService.Notes) summary += $" · 匹配 {_model.Page?.Items.Count ?? 0} 篇";
        if (query.RecordingKind is { } kind) summary += $" · {CloudRecordingInfo.NameOf(kind)}";
        if (_model.Service == CloudService.Recordings && (query.From != null || query.To != null))
            summary += query.UseCloudTime ? " · 云端修改时间" : " · 录制时间优先";
        if (query.From is { } from) summary += $" · {from:yyyy/M/d} 起";
        if (query.To is { } to) summary += $" · 至 {to:yyyy/M/d}";
        if (query.Name.Length != 0) summary += $" · “{query.Name}”";
        _scope.Text = summary;
        _scope.Tip(summary);
    }

    private void ShowFilters(Flyout flyout, string? searchScope)
    {
        if (_list is not { } list) return;
        var results = _model.PageSearch != null;
        var filter = searchScope == null ? Filter : new CloudMediaFilter(_model.PageSearch?.Query ?? _pageFilter.Query);
        flyout.Content = filter.Editor(_model.Service, results, searchScope,
            View.XamlRoot.Size.Height, value =>
            {
                flyout.Hide();
                if (!ReferenceEquals(_list, list) || _model.IsBusy) return;
                if (searchScope != null)
                {
                    _model.SearchPages(value.Query);
                    return;
                }
                if (results) _resultFilter = value;
                else _pageFilter = value;
                ApplyFilter();
            });
    }

    private void ApplyFilter()
    {
        if (_list != null && _model.Page is { } page)
        {
            var filter = Filter;
            var results = _model.PageSearch != null;
            var visible = filter.Apply(page.Items);
            if (!ReferenceEquals(_list.ItemsSource, visible)) _list.ItemsSource = visible;
            UpdateFilterButton(_browse.ActualWidth);
            if (visible.Count == 0)
                _count.Text = results ? "没有匹配项" : page.Items.Count == 0 ? "" : "本页没有匹配项";
            else if (filter.Query.IsFiltered)
                _count.Text = $"匹配 {visible.Count} / {page.Items.Count} 项";
            else
                _count.Text = results ? $"找到 {visible.Count} 项" : $"本页 {visible.Count} 项";
            _count.Tip(_count.Text);
            _all.Content = filter.Query.IsFiltered ? "全选匹配项" : results ? "全选结果" : "全选本页";
        }
        UpdateControls();
    }

    private void UpdateFilterButton(double width)
    {
        var label = Filter.IsDefault ? "筛选和排序" : "调整筛选和排序";
        _filter.Content = width < 490 ? Filter.IsDefault ? "筛选" : "已筛选" : label;
        _filter.Tip(label).Named(label);
        _search.Content = width < 370 ? _searchIcon : "跨页查找";
        _gallerySearch.Content = width < 490 ? _gallerySearchIcon : "智能搜索";
    }

    private void SetSelecting(bool selecting)
    {
        if (_list == null) return;
        if (!selecting)
        {
            _incremental.IsChecked = _preserveTime.IsChecked = false;
            if (_model.CanPreviewMedia) _layout.SelectedIndex = (int)CloudMediaLayout.Flat;
        }
        if (!selecting && _list.SelectionMode == ListViewSelectionMode.Multiple) _list.SelectedItems.Clear();
        _list.IsItemClickEnabled = !selecting;
        _list.IsMultiSelectCheckBoxEnabled = true;
        _list.SelectionMode = selecting ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
        UpdateControls();
    }

    private void ToggleAll()
    {
        if (_list == null || _model.IsBusy) return;
        if (_list.SelectedItems.Count == _list.Items.Count) _list.SelectedItems.Clear();
        else _list.SelectAll();
        UpdateControls();
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateControls();

    private void UpdateControls()
    {
        var saving = _model.SavingMedia != null;
        var selecting = _list?.SelectionMode == ListViewSelectionMode.Multiple;
        var noteSearch = _model.Service == CloudService.Notes && _model.PageSearch != null;
        View.Visibility = _list != null || saving || _model.MediaResult != null || noteSearch
            ? Visibility.Visible : Visibility.Collapsed;
        _progress.Visibility = saving ? Visibility.Visible : Visibility.Collapsed;
        _result.Visibility = _model.IsIdle && _model.MediaResult != null ? Visibility.Visible : Visibility.Collapsed;
        _selection.Visibility = selecting && !saving ? Visibility.Visible : Visibility.Collapsed;
        _browse.Visibility = _list != null && !selecting && !saving ? Visibility.Visible : Visibility.Collapsed;
        UpdateGallerySearch();
        _select.Visibility = _model.CanSelectMedia ? Visibility.Visible : Visibility.Collapsed;
        _search.Visibility = _model.PageSearchScope != null ? Visibility.Visible : Visibility.Collapsed;
        _search.IsEnabled = _model.IsIdle;
        _statistics.Visibility = _model.Service == CloudService.Recordings ? Visibility.Visible : Visibility.Collapsed;
        _statistics.IsEnabled = _model.IsIdle && _list?.Items.Count > 0;
        _filter.IsEnabled = _model.IsIdle && _model.Page?.Items.Count > 0;
        _select.IsEnabled = _model.IsIdle && _list?.Items.Count > 0;
        if (_list == null) return;
        _list.IsEnabled = !selecting || _model.IsIdle;
        if (!selecting) return;
        int count = _list.SelectedItems.Count;
        _all.IsEnabled = _model.IsIdle && _list.Items.Count > 0;
        _incremental.IsEnabled = _preserveTime.IsEnabled = _layout.IsEnabled = _model.IsIdle;
        _all.IsChecked = count == 0 ? false : count == _list.Items.Count ? true : null;
        _save.Content = _model.CanPreviewMedia ? $"预览并保存 ({count})" : $"保存原件 ({count})";
        _save.IsEnabled = _model.IsIdle && count > 0;
    }

    private void ShowProgress()
    {
        if (_model.SavingMedia is { } state)
        {
            if (state.Bytes == 0)
            {
                var stage = state.Previewing ? "正在预览" : state.Checking ? "正在核对" : "正在保存";
                var skipped = state.Skipped > 0 ? $"，跳过 {state.Skipped} 项" : "";
                var failed = state.Failed > 0 ? $"，失败 {state.Failed} 项" : "";
                _current.Text = $"{stage} {state.Completed + 1}/{state.Total}{skipped}{failed} · {state.Item.Name}";
                _current.Tip(_current.Text);
                _bar.Maximum = state.Total;
                UpdateControls();
            }
            _bytes.Text = state.Checking || state.Previewing ? "" : state.Item.Size is { } size
                ? $"{FileItem.FormatSize(state.Bytes)} / {FileItem.FormatSize(size)}" : FileItem.FormatSize(state.Bytes);
            var fraction = state.Item.Size is long total && total > 0 ? (double)state.Bytes / total : 0;
            _bar.Value = state.Completed + Math.Min(fraction, 0.99);
        }
        else
        {
            _current.Text = _bytes.Text = "";
            ToolTipService.SetToolTip(_current, null);
            UpdateControls();
        }
    }

    private void ShowResult()
    {
        _details.Hide();
        if (_model.MediaResult is not { } result)
        {
            _summary.Text = _path.Text = "";
            ToolTipService.SetToolTip(_path, null);
            UpdateControls();
            return;
        }

        var summary = result.Canceled ? "已取消" : result.Pending > 0 ? "已停止" : "";
        if (summary.Length != 0) summary += "，";
        summary += $"本次保存 {result.Paths.Count} 项";
        if (result.Skipped.Count != 0) summary += $"，跳过 {result.Skipped.Count} 项";
        if (result.Failures.Count != 0) summary += $"，失败 {result.Failures.Count} 项";
        if (result.Pending != 0) summary += $"，未完成 {result.Pending} 项";
        if (result.TimeWarnings.Count != 0) summary += $"，{result.TimeWarnings.Count} 项未保留时间";
        _summary.Text = summary;
        var successful = result.Paths.Count + result.Skipped.Count;
        _path.Text = successful == 1 ? result.Paths.FirstOrDefault() ?? result.Skipped[0] : result.Folder;
        _path.Tip(_path.Text);
        _path.Visibility = successful == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_model.RefreshingGalleryAccess)
        {
            // 设备验证重绑网格时，沿用用户最后的选择，避免用旧批次失败项覆盖它。
            UpdateControls();
            return;
        }
        // 已提交的文件不参与手动重试。详情复核后被撤下的条目也不会重新勾选。
        SetSelecting(result.Remaining.Count > 0);
        if (_list != null && result.Remaining.Count > 0)
        {
            _incremental.IsChecked = result.Options.Incremental;
            _preserveTime.IsChecked = result.Options.PreserveTime;
            if (_model.CanPreviewMedia) _layout.SelectedIndex = (int)result.Layout;
            _list.SelectedItems.Clear();
            foreach (var item in result.Remaining) _list.SelectedItems.Add(item);
        }
        UpdateControls();
    }

    private sealed record ResultLine(string Text, bool IsHeading = false);

    private void ShowDetails()
    {
        if (_model.MediaResult is not { } result) return;
        var lines = new List<ResultLine> { new(_summary.Text, true) };
        AddSection("保存失败", result.Failures);
        AddSection("已保存，未保留时间", result.TimeWarnings);
        AddSection("本次保存的原件", result.Paths);
        AddSection("已跳过 · 长度和 SHA-1 一致", result.Skipped);
        var list = ItemList.Create(lines, "原件保存结果", line => line.IsHeading ? Heading(line.Text) :
            new TextBlock { Text = line.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            Math.Clamp(View.XamlRoot.Size.Height - 96, 144, 420));
        list.Width = Math.Clamp(View.XamlRoot.Size.Width - 96, 210, 440);
        _details.Content = list;

        void AddSection(string title, IReadOnlyList<string> entries)
        {
            if (entries.Count == 0) return;
            lines.Add(new ResultLine(title, true));
            foreach (var entry in entries) lines.Add(new ResultLine(entry));
        }
    }
}
