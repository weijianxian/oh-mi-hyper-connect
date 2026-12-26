using System.ComponentModel;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.Graphics;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Devices;

internal sealed partial class RemoteFileWindow : Window
{
    private static readonly string[] Orders =
        ["默认顺序", "名称升序", "名称降序", "时间从新到旧", "时间从旧到新", "大小从大到小", "大小从小到大"];
    private readonly DeviceViewModel _device;
    private readonly RemoteFileViewModel _model;
    private readonly Grid _results = new();
    private readonly ComboBox _roots = new ComboBox
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Visibility = Visibility.Collapsed
    }.Named("手机共享目录").Tip("选择手机授权的共享目录，分类仅在默认共享中可用");
    private readonly ComboBox _category = new ComboBox
    {
        ItemsSource = RemoteFileViewModel.CategoryNames,
        SelectedIndex = 0, MinWidth = 100, PlaceholderText = "跨分类查找"
    }.Named("浏览方式");
    private readonly Button _up = IconButton("\uE74A", "返回上一级");
    private readonly Button _refresh = IconButton("\uE72C", "刷新");
    private readonly Button _filter = new Button { Content = "查找和排序" }.Tip("查找和排序，默认共享可跨分类查找 (Ctrl+F)");
    private readonly Flyout _filters = new();
    private readonly TextBlock _criteria = Detail().Centered();
    private readonly Button _select = new Button { Content = "多选" }.Tip("选择当前列表中的文件");
    private readonly CheckBox _all = new() { Content = "全选文件", IsThreeState = true, MinWidth = 0 };
    private readonly TextBlock _count = Detail().Live().Centered();
    private readonly Button _exitSelection = IconButton("\uE711", "退出多选");
    private readonly Grid _browse;
    private readonly Grid _selection;
    private readonly Button _detailsButton = new Button { Content = "详情" }.Named("查看下载结果");
    private readonly Flyout _details = new();
    private readonly Button _cancel = new() { Content = "取消" };
    private readonly Button _connect = new() { Content = "重新连接" };
    private readonly Button _download = new Button
    {
        Content = "下载", Style = Style("AccentButtonStyle")
    }.Tip("选择保存文件夹并下载");
    private readonly Border _path = new Border().Centered();
    private readonly TextBlock _status = Detail().Live();
    private readonly ProgressBar _progress = new ProgressBar().Named("手机文件操作进度");
    private IReadOnlyList<string> _rootNames = Array.Empty<string>();
    private IReadOnlyList<RemoteFileEntry> _choices = [];
    private RemoteFilePage? _displayed;
    private RemoteFileDownloadResult? _downloadResult;
    private ListView? _list;
    private bool _selecting;
    private bool _hasFiles;
    private bool _updating;
    private bool _closed;

    private RemoteFileWindow(DeviceViewModel device, RemoteFileViewModel model)
    {
        _device = device;
        _model = model;
        _browse = Columns(8, [Auto, Star, Auto, Auto], _filter, _criteria, _preview, _select);
        _selection = Columns(8, [Auto, Star, Auto], _all, _count, _exitSelection);
        _previewPane = Rows([Auto, Star], Columns(8, [Star, Auto], _previewTitle, _closePreview), _previewBody);
        _previewPane.RowSpacing = 8;
        _previewPane.Visibility = Visibility.Collapsed;
        Closed += OnClosed;
    }

    internal static Button CreateButton(MainViewModel owner, DeviceViewModel? device) =>
        new Button { Content = "浏览", IsEnabled = device?.CanBrowseRemoteFiles == true }
            .Named("浏览手机文件").OnClick((_, _) =>
            {
                if (device == null || !device.IsCurrentDevice(owner)) return;
                device.OpenRemoteFiles(model =>
                {
                    var window = new RemoteFileWindow(device, model);
                    try { window.Start(); }
                    catch
                    {
                        if (!window._closed) window.Close();
                        throw;
                    }
                });
            });

    private static Button IconButton(string glyph, string label) =>
        new Button { Content = Glyph(glyph, 16), Style = Style("SubtleButtonStyle") }.Named(label).Tip(label);

    private void Start()
    {
        Title = $"{_device.DeviceName} · 手机文件";
        SystemBackdrop = new MicaBackdrop();
        if (AppWindowTitleBar.IsCustomizationSupported()) AppWindow.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        _status.MaxLines = 3;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.IsTextSelectionEnabled = true;
        _up.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = VirtualKey.Left, Modifiers = VirtualKeyModifiers.Menu });
        _refresh.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = VirtualKey.F5 });
        _filter.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control });
        ConfigureFilters();
        _detailsButton.Flyout = _details;
        _details.Opening += (_, _) => ShowDetails();
        _details.Closed += (_, _) => _details.Content = null;
        _criteria.MaxLines = 1;
        _criteria.TextTrimming = TextTrimming.CharacterEllipsis;
        _select.Click += (_, _) =>
        {
            SetSelecting(true);
            Update();
            _all.Focus(FocusState.Programmatic);
        };
        _exitSelection.Click += (_, _) => ExitSelection();
        _all.Click += (_, _) =>
        {
            if (!_selecting || _list == null || _model.Busy) return;
            if (_list.SelectedItems.Count == _choices.Count) _list.SelectedItems.Clear();
            else _list.SelectAll();
            UpdateSelection();
        };
        _up.Click += (_, _) =>
        {
            if (_displayed is not { } page) return;
            if (page.Search != null) _model.ReturnFromSearch(page);
            else if (page.Category == RemoteFileCategory.Folders) _model.OpenAncestor(page, page.FolderPath.Count - 1);
            else _model.List(RemoteFileCategory.Folders);
        };
        _refresh.Click += (_, _) =>
        {
            if (_displayed is { Search: { } search } page) _model.Search(page, search.Query, page.Filter);
            else _model.List(_displayed?.Category ?? RemoteFileCategory.Folders, _displayed?.Folder);
        };
        _cancel.Click += (_, _) => _model.Cancel();
        _connect.Click += (_, _) => _model.Connect();
        _preview.Click += PreviewClicked;
        _closePreview.Click += (_, _) => ExitPreview();
        _download.Click += (_, _) =>
        {
            if (_list == null || _displayed == null) return;
            if (_selecting)
            {
                var selection = _list.SelectedItems.Count == _choices.Count ? _choices :
                    _list.SelectedItems.OfType<RemoteFileEntry>().ToArray();
                _model.Download(_displayed, selection, ChooseFolderAsync);
            }
            else if (SelectedFile is { IsFolder: false } entry)
                _model.Download(_displayed, [entry], ChooseFolderAsync);
        };
        _category.SelectionChanged += (_, _) =>
        {
            if (_updating || _selecting || _category.SelectedIndex < 0) return;
            var category = (RemoteFileCategory)_category.SelectedIndex;
            if (_displayed?.Search != null || category != (_displayed?.Category ?? RemoteFileCategory.Folders))
                _model.List(category);
        };
        _roots.SelectionChanged += (_, _) =>
        {
            if (!_updating && !_selecting && _roots.SelectedIndex >= 0 &&
                _roots.SelectedIndex != (_displayed?.RootIndex ?? 0))
                _model.OpenRoot(_roots.SelectedIndex);
        };

        var bar = Columns(6, [Auto, Auto, Star, Auto], _up, _category, _path, _refresh);
        var tools = Stack(6, _roots, bar, new Grid { Children = { _browse, _selection } });
        var footer = Columns(8, [Star, Auto], _status, Inline(6, _cancel, _connect, _detailsButton, _download));
        var body = new Grid { Children = { _results, _previewPane } };
        var root = Rows([Auto, Auto, Star, Auto], tools, _progress, body, footer);
        root.RowSpacing = 8;
        root.Padding = new Thickness(16);
        root.Loaded += OnLoaded;
        root.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Escape) return;
            if (_model.Searching) _model.Cancel();
            else if (_model.Busy) return;
            else if (_previewEntry != null) ExitPreview();
            else if (_selecting) ExitSelection();
            else if (_displayed is { Search: not null } page) _model.ReturnFromSearch(page);
            else return;
            args.Handled = true;
        };
        Content = root;

        _model.Changed += Update;
        _model.ActivationRequested += BringForward;
        _device.PropertyChanged += DeviceChanged;
        Activate();
        if (!_closed) _model.Connect();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        ((Grid)sender).Loaded -= OnLoaded;
        if (_closed || AppWindow.Presenter is not OverlappedPresenter presenter) return;
        double scale = Content.XamlRoot.RasterizationScale;
        presenter.PreferredMinimumWidth = (int)(336 * scale);
        presenter.PreferredMinimumHeight = (int)(360 * scale);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = (int)Math.Min(760 * scale, area.Width * 0.9);
        int height = (int)Math.Min(640 * scale, area.Height * 0.9);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
    }

    private void BringForward()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
    }

    private async Task<string?> ChooseFolderAsync(CancellationToken token)
    {
        var picker = new FolderPicker(AppWindow.Id)
        {
            Title = "选择手机文件的保存位置", CommitButtonText = "保存到此文件夹"
        };
        var folder = await picker.PickSingleFolderAsync().AsTask(token);
        return folder?.Path;
    }

    private void ConfigureFilters()
    {
        var across = new CheckBox { Content = "跨分类查找" };
        var scope = Detail($"默认共享中的图片、视频、文档、音频和压缩包，最多 {RemoteFileSearch.MaxResults} 项。");
        var name = new TextBox
        {
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        var order = new ComboBox
        {
            Header = "排序", ItemsSource = Orders, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var apply = new Button { Content = "应用", Style = Style("AccentButtonStyle") };
        apply.Click += (_, _) => Apply();
        var reset = new Button { Content = "重置" }.OnClick((_, _) => Apply(resetFilter: true));
        var editor = Page(Stack(10, name, Stack(2, across, scope), order, Inline(8, apply, reset)));
        editor.Width = 232;
        editor.Padding = new Thickness(0, 0, 8, 0);
        _filter.Flyout = _filters;
        _filters.Content = editor;
        _filters.Opening += (_, _) =>
        {
            if (_displayed is not { } page) return;
            editor.MaxHeight = Math.Clamp(Content.XamlRoot.Size.Height - 96, 144, 340);
            across.Visibility = page.RootIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            across.IsChecked = false;
            UpdateScope(page);
            name.Text = page.Filter.Name;
            order.SelectedIndex = (int)page.Filter.Order;
        };
        _filters.Opened += (_, _) =>
        {
            name.Focus(FocusState.Programmatic);
            name.SelectAll();
        };
        _filters.Closed += (_, _) => name.Text = "";
        across.Click += (_, _) =>
        {
            if (_displayed is not { } page) return;
            UpdateScope(page);
            if (page.Search is not { } search) return;
            if (across.IsChecked == true && name.Text.Length == 0) name.Text = search.Query;
            else if (across.IsChecked != true && name.Text == search.Query) name.Text = page.Filter.Name;
        };
        name.TextChanged += (_, _) => UpdateApply();
        name.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            Apply();
        };
        void UpdateScope(RemoteFilePage page)
        {
            bool searching = across.IsChecked == true;
            bool folders = !searching && !page.IncludesPaths;
            name.Header = folders ? "按名称查找" : !searching && page.Search != null
                ? "在结果中筛选名称或路径" : "按文件名或相对路径查找";
            name.MaxLength = folders ? 255 : 4096;
            name.PlaceholderText = folders ? "当前文件夹" : "例如 DCIM/Camera";
            scope.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
            apply.Content = searching ? "查找" : "应用";
            UpdateApply();
        }
        void UpdateApply() => apply.IsEnabled = across.IsChecked != true || RemoteFileSearch.IsValidQuery(name.Text);

        void Apply(bool resetFilter = false)
        {
            if (_displayed is not { } page || _model.Busy || _selecting || order.SelectedIndex < 0 ||
                !resetFilter && !apply.IsEnabled) return;
            var filter = resetFilter ? new RemoteFileFilter() : new RemoteFileFilter(name.Text.Trim(),
                (RemoteFileOrder)order.SelectedIndex);
            bool searching = !resetFilter && across.IsChecked == true;
            _filters.Hide();
            if (searching) _model.Search(page, filter.Name, new RemoteFileFilter(Order: filter.Order));
            else _model.Filter(page, filter);
        }
    }

    private void Update()
    {
        if (_closed) return;
        var page = _model.Page;
        bool ready = _model.Connected && !_model.Busy;
        if (!ready || !ReferenceEquals(_displayed, page)) ClearPreview();
        if (!ReferenceEquals(_displayed, page)) ShowPage(page);
        if (!ReferenceEquals(_downloadResult, _model.Result)) ShowResult(_model.Result);
        bool browsing = ready && !_selecting;
        bool canNavigate = _model.CanNavigate && !_selecting;
        bool previewing = _previewEntry != null;
        _roots.IsEnabled = _category.IsEnabled = _refresh.IsEnabled = canNavigate;
        if (_path.Child is BreadcrumbBar path) path.IsEnabled = canNavigate;
        _category.Visibility = page is { RootIndex: > 0 } ? Visibility.Collapsed : Visibility.Visible;
        _results.IsHitTestVisible = ready;
        _results.Visibility = previewing ? Visibility.Collapsed : Visibility.Visible;
        _previewPane.Visibility = previewing ? Visibility.Visible : Visibility.Collapsed;
        _up.IsEnabled = canNavigate && page != null && (page.Folder != null || page.IncludesPaths);
        _browse.Visibility = !_selecting && !previewing && page != null ? Visibility.Visible : Visibility.Collapsed;
        _selection.Visibility = _selecting ? Visibility.Visible : Visibility.Collapsed;
        _filter.IsEnabled = browsing && !previewing && page != null;
        _preview.Visibility = _model.SupportsPreview ? Visibility.Visible : Visibility.Collapsed;
        _select.IsEnabled = browsing && !previewing && _hasFiles;
        _all.IsEnabled = _exitSelection.IsEnabled = ready;
        _detailsButton.Visibility = ready && _downloadResult != null ? Visibility.Visible : Visibility.Collapsed;
        if (_list != null) _list.IsEnabled = ready;
        _updating = true;
        if (!ReferenceEquals(_rootNames, _model.Roots))
        {
            _rootNames = _model.Roots;
            _roots.ItemsSource = _rootNames;
            _roots.Visibility = _rootNames.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (!_model.Busy)
        {
            _category.SelectedIndex = page?.Search != null ? -1 : (int)(page?.Category ?? RemoteFileCategory.Folders);
            _roots.SelectedIndex = _rootNames.Count == 0 ? -1 : page?.RootIndex ?? 0;
        }
        _updating = false;
        _status.Text = _previewEntry == null ? _model.Status :
            $"{FileItem.FormatSize(_previewEntry.Size)} · {_previewEntry.RelativePath}";
        _status.Tip(_status.Text);
        _progress.Visibility = _model.Busy ? Visibility.Visible : Visibility.Collapsed;
        _progress.IsIndeterminate = _model.Busy && _model.Percent == null;
        _progress.Value = _model.Percent ?? 0;
        _cancel.Visibility = _model.Busy ? Visibility.Visible : Visibility.Collapsed;
        _connect.Visibility = !_model.Connected && !_model.Busy ? Visibility.Visible : Visibility.Collapsed;
        _download.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelection();
    }

    private void ShowPath(RemoteFilePage? page)
    {
        if (_path.Child is BreadcrumbBar previous)
        {
            previous.ItemClicked -= OnPathClicked;
            previous.ItemsSource = null;
        }
        _path.Child = null;
        var back = page?.Search != null ? "返回原列表 (Alt+←)" : "返回上一级";
        _up.Named(back).Tip(back);
        if (page?.Search is { } search)
        {
            _path.Child = new TextBlock
            {
                Text = $"“{search.Query}”", TextTrimming = TextTrimming.CharacterEllipsis
            }.Tip($"跨分类查找 · {search.Query}");
            return;
        }
        var roots = _model.Roots;
        if (page?.Category != RemoteFileCategory.Folders || page.RootIndex >= roots.Count) return;

        string root = page.RootIndex == 0 ? "手机存储" : roots[page.RootIndex];
        string[] names = [root, .. page.FolderPath.Select(folder => folder.Name)];
        string fullPath = string.Join(" / ", names);
        // 星号列约束可用宽度，BreadcrumbBar 自动将容纳不下的祖先收进省略号菜单。
        var bar = new BreadcrumbBar { ItemsSource = names, MinWidth = 0 }
            .Named($"手机文件路径，{fullPath}").Tip(fullPath);
        bar.ItemClicked += OnPathClicked;
        _path.Child = bar;
    }

    private void OnPathClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (_closed || _selecting || !ReferenceEquals(sender, _path.Child) || _displayed is not { } page) return;
        _model.OpenAncestor(page, args.Index);
    }

    private void ShowPage(RemoteFilePage? page)
    {
        var previous = _displayed;
        var focused = _list?.SelectedItem as RemoteFileEntry;
        _filters.Hide();
        _displayed = page;
        ShowPath(page);
        ClearList();
        _selecting = _hasFiles = false;
        _choices = [];
        _criteria.Text = "";
        ToolTipService.SetToolTip(_criteria, null);
        if (page == null) return;
        var filter = page.Filter;
        var order = filter.Order == RemoteFileOrder.Default ? "" : Orders[(int)filter.Order];
        _criteria.Text = filter.Name.Length == 0 ? order : order.Length == 0 ? $"“{filter.Name}”" : $"“{filter.Name}” · {order}";
        _criteria.Tip(_criteria.Text);
        _all.Content = page.Search == null && filter.Name.Length == 0 ? "全选文件" : "全选匹配文件";
        if (page.Visible.Count == 0) return;

        _hasFiles = page.Visible.Any(entry => !entry.IsFolder);
        bool showParent = page.IncludesPaths;
        var list = ItemList.Create(page.Visible, "手机文件", entry => Row(entry, showParent));
        list.SelectionMode = ListViewSelectionMode.Single;
        list.SingleSelectionFollowsFocus = false;
        list.IsItemClickEnabled = true;
        list.SelectionChanged += OnSelectionChanged;
        list.ItemClick += OnItemClick;
        _list = list;
        if (ReferenceEquals(previous?.Listing, page.Listing) && focused != null && page.Visible.Contains(focused))
        {
            list.SelectedItem = focused;
            list.Loaded += FocusSelection;
        }
        else if (!showParent && previous != null && previous.RootIndex == page.RootIndex &&
            previous.FolderPath.Count > page.FolderPath.Count)
        {
            // 跨级返回时定位到刚离开的分支。路径只用于找回列表焦点，后续操作仍使用新列表的对象。
            var branch = previous.FolderPath[page.FolderPath.Count];
            if (page.Visible.FirstOrDefault(entry => entry.IsFolder && entry.RelativePath == branch.RelativePath)
                is { } selected)
            {
                list.SelectedItem = selected;
                list.Loaded += FocusSelection;
            }
        }
        _results.Children.Add(list);
    }

    private void ClearList()
    {
        if (_list == null) return;
        _list.Loaded -= FocusSelection;
        _list.SelectionChanged -= OnSelectionChanged;
        _list.ItemClick -= OnItemClick;
        _list.ItemsSource = null;
        _results.Children.Clear();
        _list = null;
    }

    private void OnItemClick(object sender, ItemClickEventArgs args)
    {
        if (!_closed && !_selecting && ReferenceEquals(sender, _list) && !_model.Busy &&
            args.ClickedItem is RemoteFileEntry { IsFolder: true } folder)
            _model.List(RemoteFileCategory.Folders, folder);
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateSelection();

    private void FocusSelection(object sender, RoutedEventArgs args)
    {
        if (sender is not ListView list || list != _list || _closed) return;
        list.Loaded -= FocusSelection;
        if (list.SelectedItem is not RemoteFileEntry selected) return;
        list.ScrollIntoView(selected);
        list.UpdateLayout();
        if (list.ContainerFromItem(selected) is ListViewItem item) item.Focus(FocusState.Programmatic);
    }

    private void ExitSelection()
    {
        SetSelecting(false);
        Update();
        _select.Focus(FocusState.Programmatic);
    }

    private void SetSelecting(bool selecting)
    {
        if (_list == null || _displayed == null || _selecting == selecting || _model.Busy) return;
        var current = _list.SelectedItem as RemoteFileEntry;
        _list.SelectionChanged -= OnSelectionChanged;
        _list.Loaded -= FocusSelection;
        if (_selecting) _list.SelectedItems.Clear();
        _list.SelectedIndex = -1;
        _selecting = selecting;
        _list.IsItemClickEnabled = !selecting;
        _list.IsMultiSelectCheckBoxEnabled = true;
        _list.SelectionMode = selecting ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
        // 原生全选和键盘全选都只作用于匹配的文件，目录仅在浏览模式提供导航。
        _choices = selecting ? _displayed.Visible.Where(entry => !entry.IsFolder).ToArray() : [];
        _list.ItemsSource = selecting ? _choices : _displayed.Visible;
        if (selecting && current is { IsFolder: false }) _list.SelectedItems.Add(current);
        _list.SelectionChanged += OnSelectionChanged;
    }

    private RemoteFileEntry? SelectedFile => _previewEntry ?? _list?.SelectedItem as RemoteFileEntry;

    private void UpdateSelection()
    {
        var file = SelectedFile;
        _preview.IsEnabled = !_selecting && _previewEntry == null && !_model.Busy && _model.SupportsPreview &&
            file != null && RemoteFilePreview.KindOf(file) != null;
        _preview.Named(_preview.IsEnabled && file != null ? $"预览 {file.Name}" : "预览所选图片或文本");
        if (_selecting && _list != null)
        {
            int selected = _list.SelectedItems.Count;
            _all.IsChecked = selected == 0 ? false : selected == _choices.Count ? true : null;
            _count.Text = $"已选 {selected:N0} / {_choices.Count:N0}";
            _download.IsEnabled = selected > 0 && !_model.Busy;
            _download.Named($"下载选中的 {selected:N0} 个文件");
            return;
        }
        _download.IsEnabled = file is { IsFolder: false } && !_model.Busy;
        _download.Named(file is { IsFolder: false } ? $"下载 {file.Name}" : "下载所选文件");
    }

    private void ShowResult(RemoteFileDownloadResult? result)
    {
        _details.Hide();
        _details.Content = null;
        _downloadResult = result;
        if (result == null || !_selecting || _list == null || result.Saved == 0) return;
        if (result.Saved == result.Items.Count)
        {
            SetSelecting(false);
            return;
        }

        // 避免对大批选中项逐条移除。已提交的连续区间一次取消勾选，失败和未开始项留给用户重试。
        var saved = new HashSet<RemoteFileEntry>(result.Items.Where(item => item.SavedName != null)
            .Select(item => item.Entry), ReferenceEqualityComparer.Instance);
        _list.SelectionChanged -= OnSelectionChanged;
        int start = -1;
        for (int i = 0; i <= _choices.Count; i++)
        {
            if (i < _choices.Count && saved.Contains(_choices[i]))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                _list.DeselectRange(new ItemIndexRange(start, (uint)(i - start)));
                start = -1;
            }
        }
        _list.SelectionChanged += OnSelectionChanged;
    }

    private void ShowDetails()
    {
        if (_downloadResult is not { } result || _model.Busy) return;
        var size = Content.XamlRoot.Size;
        var path = Detail(result.Folder).Tip(result.Folder);
        path.IsTextSelectionEnabled = true;
        path.MaxLines = 2;
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        var list = ItemList.Create(result.Items, "逐项下载结果", item =>
        {
            var name = new TextBlock
            {
                Text = item.Entry.RelativePath, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
            }.Tip(item.Entry.RelativePath);
            var message = item.SavedName != null ? $"已保存 · {Path.Combine(result.Folder, item.SavedName)}"
                : item.Failure != null ? $"失败 · {item.Failure}" : "未完成";
            var detail = Detail(message);
            detail.IsTextSelectionEnabled = true;
            return Stack(2, name, detail).Named($"{item.Entry.RelativePath}，{message}");
        }, Math.Clamp(size.Height - 188, 92, 360));
        var content = Stack(6, Heading(result.Summary), path, list);
        content.Width = Math.Clamp(size.Width - 96, 210, 476);
        _details.Content = content;
    }

    private static Grid FileTitle(FileItem file)
    {
        var title = Columns(0, [Star, Auto],
            new TextBlock { Text = file.Name, TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Text = file.Extension });
        title.HorizontalAlignment = HorizontalAlignment.Left;
        return title;
    }

    private static Grid Row(RemoteFileEntry entry, bool showParent)
    {
        var file = new FileItem(new TransferFile(entry.Name, entry.Size));
        string metadata = entry.IsFolder ? "文件夹" : file.SizeText;
        if (entry.Modified is { } time) metadata += $" · {time.ToLocalTime():yyyy/M/d HH:mm}";
        int separator = entry.RelativePath.LastIndexOf('/');
        if (showParent && separator > 0)
            metadata += $" · {entry.RelativePath[..separator]}";
        var detail = Detail(metadata);
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        detail.MaxLines = 1;
        var icon = Glyph(entry.IsFolder ? "\uE8B7" : "\uE8A5", 18);
        var row = Columns(10, [Auto, Star, Auto], icon, Stack(2, FileTitle(file), detail),
            entry.IsFolder ? Glyph("\uE76C", 12) : new Grid());
        row.Padding = new Thickness(8, 4, 8, 4);
        return row.Named($"{entry.Name}，{metadata}").Tip(entry.RelativePath);
    }

    private void DeviceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_closed) return;
        if (!_device.CanBrowseRemoteFiles) Close();
        else if (args.PropertyName == nameof(DeviceViewModel.DeviceName)) Title = $"{_device.DeviceName} · 手机文件";
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _device.PropertyChanged -= DeviceChanged;
        _model.Changed -= Update;
        _model.ActivationRequested -= BringForward;
        _device.ReleaseRemoteFiles(_model);
        _details.Hide();
        _filters.Hide();
        _details.Content = _filters.Content = null;
        _roots.ItemsSource = null;
        _rootNames = Array.Empty<string>();
        ClearPreview();
        ShowPath(null);
        ClearList();
        _displayed = null;
        _downloadResult = null;
        _choices = [];
    }
}
