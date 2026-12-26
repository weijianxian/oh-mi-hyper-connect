using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class CloudNoteReader
{
    private readonly TextBox _filter = SearchBox("搜索本页笔记").Tip("搜索本页的标题和摘要");
    private readonly TextBlock _empty = Detail("本页没有匹配的笔记。").Live();
    private readonly CheckBox _all = new CheckBox { Content = "全选", MinWidth = 0 }.Named("全选筛选后的笔记");
    private readonly Button _export = new Button { Content = "导出" }.Tip("将所选笔记导出为 Markdown");
    private bool _selecting;
    private bool _changingList;

    private Grid CreateBrowser()
    {
        if (_model.PageSearch != null)
        {
            _filter.PlaceholderText = "在查找结果中筛选";
            _filter.Named(_filter.PlaceholderText).Tip("筛选查找结果中的标题和摘要");
            _empty.Text = "没有匹配的笔记。";
        }
        var choose = ToolButton("\uE762", "多选并导出笔记");
        choose.Visibility = _model.CanExportNotes ? Visibility.Visible : Visibility.Collapsed;
        choose.Bind(Control.IsEnabledProperty, _model, nameof(_model.IsIdle));
        _filter.Bind(Control.IsEnabledProperty, _model, nameof(_model.IsIdle));
        _filter.TextChanged += (_, _) => FilterNotes();
        _filter.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter || _selecting || _list.Items.Count == 0) return;
            args.Handled = true;
            _list.SelectedIndex = 0;
            ReadSelection();
            if (_wide) FocusSelection();
        };
        _all.Click += (_, _) =>
        {
            if (_model.IsBusy || !IsCurrent) return;
            if (_list.SelectedItems.Count == _list.Items.Count) _list.SelectedItems.Clear();
            else _list.SelectAll();
        };
        if (_model.CanExportNoteArchives || _model.CanGroupNotes)
            _export.Flyout = ExportMenu(_model.CanExportNoteArchives,
                () => _model.CanGroupNotes && _list.SelectedItems.Cast<CloudServiceItem>()
                    .Any(item => item.Note?.FolderId is { Length: > 0 }), ExportSelected);
        else _export.Click += (_, _) => ExportSelected(false, false);

        void ExportSelected(bool includeImages, bool byFolder)
        {
            if (!IsCurrent || !_selecting) return;
            var selection = _list.SelectedItems.Cast<CloudServiceItem>().ToArray();
            _model.ExportNotes(_page, selection, saved =>
            {
                if (!IsCurrent || !_selecting) return;
                // 只撤销已成功导出的勾选，取消或失败后可直接继续剩余项。
                for (var i = 0; i < _list.SelectedItems.Count; i++)
                {
                    if (!ReferenceEquals(saved, _list.SelectedItems[i])) continue;
                    _list.SelectedItems.RemoveAt(i);
                    break;
                }
            }, includeImages, byFolder);
        }
        var select = Columns(8, [Star, Auto], _all, _export);
        select.Visibility = Visibility.Collapsed;
        var tools = Columns(6, [Star, Auto], _filter, choose);
        var filters = CreateNoteFilters();
        _empty.Visibility = _list.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var browser = Rows([Auto, Auto, Auto, Star], tools, new Grid { Children = { filters, select } }, _empty, _list);
        browser.RowSpacing = 4;
        CloudServiceItem? previous = null;
        choose.Click += (_, _) => ToggleSelection();
        browser.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Escape || _model.IsBusy) return;
            if (_selecting) ToggleSelection();
            else if (_filter.Text.Length != 0) _filter.Text = "";
            else return;
            args.Handled = true;
        };
        return browser;

        void ToggleSelection()
        {
            if (!IsCurrent || _model.IsBusy) return;
            _selecting = !_selecting;
            if (_selecting) previous = _list.SelectedItem as CloudServiceItem;
            _changingList = true;
            _list.SingleSelectionFollowsFocus = false;
            _list.SelectedIndex = -1;
            _list.IsItemClickEnabled = !_selecting;
            _list.SelectionMode = _selecting ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
            if (!_selecting)
            {
                _list.SelectedItem = previous;
                _list.SingleSelectionFollowsFocus = _wide;
            }
            _changingList = false;
            _filter.IsReadOnly = _selecting;
            filters.Visibility = _selecting ? Visibility.Collapsed : Visibility.Visible;
            select.Visibility = _selecting ? Visibility.Visible : Visibility.Collapsed;
            var label = _selecting ? "取消多选" : "多选并导出笔记";
            choose.Content = Glyph(_selecting ? "\uE711" : "\uE762", 16);
            choose.Named(label).Tip(label);
            UpdatePanes();
            if (_selecting) UpdateSelection();
            else if (_wide) ReadSelection();
        }
    }

    private Grid CreateNoteFilters()
    {
        var folder = new ComboBox
        {
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        }.Named("按文件夹筛选笔记").Bind(Control.IsEnabledProperty, _model, nameof(_model.IsIdle));
        var labels = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        AddFolder(null, "全部笔记");
        AddFolder("", "未分类");
        var folders = _page.Items.Select(item => item.Note).OfType<CloudNoteMetadata>()
            .Where(note => note.FolderId != null)
            .DistinctBy(note => note.FolderId)
            .OrderBy(note => note.FolderName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(note => note.FolderId, StringComparer.Ordinal);
        foreach (var note in folders) AddFolder(note.FolderId, note.FolderName ?? "未命名文件夹");
        if (folder.SelectedIndex < 0) AddFolder(_model.NoteOptions.FolderId, "所选文件夹（无匹配项）");
        folder.SelectionChanged += (_, _) =>
        {
            if (!IsCurrent || _selecting || _model.IsBusy || folder.SelectedItem is not ComboBoxItem item) return;
            _model.NoteOptions = _model.NoteOptions with { FolderId = item.Tag as string };
            if (item.Content is string label) folder.Tip(label);
            FilterNotes(selectFirst: true);
        };

        var sort = ToolButton("\uE8CB", SortLabel())
            .Bind(Control.IsEnabledProperty, _model, nameof(_model.IsIdle));
        sort.Flyout = new MenuFlyout
        {
            Items = { SortOption("按修改时间", false), SortOption("按创建时间", true) }
        };
        return Columns(6, [Star, Auto], folder, sort);

        void AddFolder(string? id, string name)
        {
            var label = name;
            for (var i = 2; !labels.Add(label); i++) label = $"{name}（{i}）";
            var item = new ComboBoxItem { Content = label, Tag = id }.Tip(label);
            folder.Items.Add(item);
            if (_model.NoteOptions.FolderId != id) return;
            folder.SelectedItem = item;
            folder.Tip(label);
        }

        string SortLabel() => _model.NoteOptions.ByCreated
            ? "置顶优先，按创建时间从新到旧" : "置顶优先，按修改时间从新到旧";

        RadioMenuFlyoutItem SortOption(string text, bool byCreated)
        {
            var option = new RadioMenuFlyoutItem { Text = text, IsChecked = _model.NoteOptions.ByCreated == byCreated };
            option.Click += (_, _) =>
            {
                if (!IsCurrent || _selecting || _model.IsBusy || _model.NoteOptions.ByCreated == byCreated) return;
                _model.NoteOptions = _model.NoteOptions with { ByCreated = byCreated };
                sort.Named(SortLabel()).Tip(SortLabel());
                FilterNotes(selectFirst: true);
            };
            return option;
        }
    }

    private void UpdateSelection()
    {
        int count = _list.SelectedItems.Count;
        _all.IsEnabled = _list.Items.Count > 0;
        _all.IsChecked = count == 0 ? false : count == _list.Items.Count ? true : null;
        _export.Content = $"导出为 Markdown ({count})";
        _export.IsEnabled = count != 0;
    }

    private void FilterNotes(bool selectFirst = false)
    {
        if (!IsCurrent || _selecting || _model.IsBusy) return;
        _model.NoteOptions = _model.NoteOptions with { Query = _filter.Text };
        var items = _model.NoteOptions.Apply(_page);
        var selected = _list.SelectedItem;
        _changingList = true;
        _list.ItemsSource = items;
        _list.SelectedIndex = Array.FindIndex(items, item => ReferenceEquals(item, selected));
        if (_list.SelectedIndex < 0 && _wide && selectFirst && items.Length > 0) _list.SelectedIndex = 0;
        _changingList = false;
        _empty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_list.SelectedItem == null) _model.CloseNote();
        else if (_wide && !ReferenceEquals(_list.SelectedItem, selected)) ReadSelection();
        else if (!selectFirst && _body != null)
        {
            CloseFind(focus: false);
            LocateFilterMatch();
        }
    }

    private void HighlightFilter(TextBlock label)
    {
        var query = _filter.Text.Trim();
        if (query.Length == 0) return;
        var index = label.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index >= 0) Highlight(label, index, query.Length);
    }
}
