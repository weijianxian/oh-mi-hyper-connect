using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class CloudFileBrowser
{
    private readonly CloudViewModel _model;
    private readonly TextBox _search = new TextBox
    {
        PlaceholderText = "按名称或路径查找云盘文件",
        IsSpellCheckEnabled = false,
        IsTextPredictionEnabled = false,
        MaxLength = 32767
    }.Named("在当前云盘快照中查找文件和文件夹");
    private readonly TextBlock _folder = Detail();
    private readonly TextBox _selection = new TextBox
    {
        IsReadOnly = true, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
    }.Named("所选项目的完整路径");
    private readonly Grid _results = new();
    private bool _updating;

    internal Border View { get; }

    internal CloudFileBrowser(CloudViewModel model)
    {
        _model = model;
        var root = IconButton("\uE80F", "返回云盘根目录", model.BrowseRoot)
            .Bind(Control.IsEnabledProperty, model, nameof(model.IsIdle));
        var up = IconButton("\uE72B", "返回上一级或退出查找", model.GoUp)
            .Bind(Control.IsEnabledProperty, model, nameof(model.CanGoUp));
        var find = IconButton("\uE721", "查找", () => model.Search(_search.Text))
            .Bind(Control.IsEnabledProperty, model, nameof(model.IsIdle));
        _search.Bind(Control.IsEnabledProperty, model, nameof(model.IsIdle));
        _search.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            model.Search(_search.Text);
        };
        _search.TextChanged += (_, _) =>
        {
            if (!_updating && _search.Text.Length == 0 && (model.ReadingFiles || model.Listing is { Query.Length: > 0 }))
                model.Search("");
        };
        var tools = Columns(6, [Auto, Auto, Star, Auto], root, up, _search, find);
        var progress = new ProgressRing { Width = 16, Height = 16 }
            .Bind(ProgressRing.IsActiveProperty, model, nameof(model.ReadingFiles))
            .VisibleWhen(model, nameof(model.ReadingFiles));
        var summary = Detail().Live().Bind(TextBlock.TextProperty, model, nameof(model.FileMessage));
        _folder.MaxLines = 1;
        _folder.TextTrimming = TextTrimming.CharacterEllipsis;
        var location = Columns(8, [Star, Auto], _folder, Inline(6, progress, summary));
        var feedback = Detail().Live().Bind(TextBlock.TextProperty, model, nameof(model.FileSaveMessage));
        feedback.IsTextSelectionEnabled = true;
        var open = new HyperlinkButton { Content = "打开保存位置" }.VisibleWhen(model, nameof(model.HasSavedFile));
        open.Click += async (sender, _) =>
        {
            var button = (HyperlinkButton)sender;
            button.IsEnabled = false;
            try
            {
                await model.OpenSavedFolderAsync(static (folder, token) =>
                    Launcher.LaunchFolderPathAsync(folder).AsTask(token));
            }
            finally { button.IsEnabled = true; }
        };
        var saveStatus = Columns(8, [Star, Auto], feedback.Centered(), open)
            .VisibleWhen(model, nameof(model.HasFileSaveMessage));
        View = Card(Stack(8, tools, location, saveStatus, _results, _selection))
            .VisibleWhen(model, nameof(model.ShowFiles));
        View.Loaded += (_, _) =>
        {
            model.PropertyChanged += Changed;
            ShowListing(model.Listing);
        };
        View.Unloaded += (_, _) =>
        {
            model.PropertyChanged -= Changed;
            ShowListing(null);
        };
    }

    internal static async Task<string?> PickSavePathAsync(WindowId windowId, SemaphoreSlim dialogGate,
        string name, CancellationToken token)
    {
        await dialogGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            var picker = new FileSavePicker(windowId)
            {
                Title = "另存云盘文件",
                SuggestedFileName = name,
                ShowOverwritePrompt = false
            };
            var file = await picker.PickSaveFileAsync().AsTask(token);
            return file?.Path;
        }
        finally { dialogGate.Release(); }
    }

    private static Button IconButton(string icon, string label, Action action) =>
        new Button { Content = Glyph(icon, 16), Style = Style("SubtleButtonStyle") }
            .Named(label).Tip(label).OnClick((_, _) => action());

    private void Changed(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(_model.Listing) ||
            args.PropertyName == nameof(_model.ShowFiles) && !_model.ShowFiles)
            ShowListing(_model.ShowFiles ? _model.Listing : null);
    }

    private void ShowListing(CloudFileListing? listing)
    {
        _results.Children.Clear();
        _updating = true;
        _search.Text = listing?.Query ?? "";
        _updating = false;
        _folder.Text = listing switch
        {
            { Query.Length: > 0 } => "全盘查找",
            { Folder: { } folder } => Path.Join("小米云盘", folder.RelativePath),
            _ => "小米云盘"
        };
        _folder.Tip(_folder.Text);
        ShowSelection(null);
        if (listing is not { Entries.Count: > 0 }) return;

        var searching = listing.Query.Length > 0;
        var list = ItemList.Create(listing.Entries, searching ? "查找结果" : "当前目录",
            entry => Row(listing, entry), maxHeight: 336)
            .Bind(Control.IsEnabledProperty, _model, nameof(_model.IsIdle));
        list.SelectionMode = ListViewSelectionMode.Single;
        list.SingleSelectionFollowsFocus = false;
        list.IsItemClickEnabled = true;
        list.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is CloudEntry entry) _model.Activate(listing, entry);
        };
        list.SelectionChanged += (sender, _) =>
        {
            if (_model.IsCurrent(listing) && sender is ListView current)
                ShowSelection(current.SelectedItem as CloudEntry);
        };
        if (listing.Selected is { } selected)
        {
            list.SelectedItem = selected;
            list.Loaded += (sender, _) =>
            {
                if (!_model.IsCurrent(listing) || sender is not ListView current) return;
                current.ScrollIntoView(selected);
                current.UpdateLayout();
                if (current.ContainerFromItem(selected) is ListViewItem row) row.Focus(FocusState.Programmatic);
            };
        }
        _results.Children.Add(list);
    }

    private void ShowSelection(CloudEntry? entry)
    {
        // 只展示映射路径。即使系统启用了预览，也不打开占位符或请求文件图标。
        _selection.Text = entry == null ? "" : Path.Join(_model.RootPath, entry.RelativePath);
        _selection.Tip(_selection.Text);
        _selection.Visibility = entry == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private FrameworkElement Row(CloudFileListing listing, CloudEntry entry)
    {
        var searching = listing.Query.Length > 0;
        var item = entry.Item;
        var name = Path.GetFileName(entry.RelativePath);
        var extension = item.IsFolder ? "" : Path.GetExtension(name);
        if (extension.Length > 12 || extension.Length == name.Length) extension = "";
        var title = Columns(0, [Star, Auto],
            new TextBlock { Text = name[..^extension.Length], TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Text = extension });
        title.HorizontalAlignment = HorizontalAlignment.Left;
        var metadata = item.IsFolder ? "文件夹" : FileItem.FormatSize(item.Size);
        if (item.Modified is { } modified) metadata += $" · {modified.ToLocalTime():yyyy/M/d HH:mm}";
        if (searching)
        {
            var parent = Path.GetDirectoryName(entry.RelativePath);
            metadata += " · " + (string.IsNullOrEmpty(parent) ? "小米云盘" : parent);
        }
        var detail = Detail(metadata);
        detail.MaxLines = 1;
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        var icon = Glyph(item.IsFolder ? "\uE8B7" : "\uE8A5", 18);
        FrameworkElement? action = item.IsFolder ? Glyph("\uE76C", 12) : searching ? Glyph("\uE81D", 16) : null;
        if (!item.IsFolder && _model.SupportsFileSave)
        {
            var save = new Button { Content = "另存为…", Style = Style("SubtleButtonStyle") }
                .Named($"另存为，{name}").Tip($"将「{name}」另存到本机")
                .Bind(Control.IsEnabledProperty, _model, nameof(_model.CanSaveFile));
            save.Click += async (sender, _) =>
            {
                await _model.SaveFileAsync(listing, entry);
                if (sender is Button { IsLoaded: true } button && _model.IsCurrent(listing))
                    button.Focus(FocusState.Programmatic);
            };
            action = action == null ? save : Inline(8, action, save);
        }
        var info = Stack(2, title, detail);
        var row = action == null ? Columns(10, [Auto, Star], icon, info)
            : Columns(10, [Auto, Star, Auto], icon, info, action);
        row.Padding = new Thickness(8, 4, 8, 4);
        var hint = item.IsFolder ? "进入文件夹" : searching ? "定位到所在目录" : "显示完整路径";
        return row.Named($"{name}，{metadata}，{hint}").Tip($"{hint}\n{entry.RelativePath}");
    }
}
