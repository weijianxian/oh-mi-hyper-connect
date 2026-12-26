using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using OhMyHyperConnect.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class CloudNoteReader
{
    private readonly Button _search = ToolButton("\uE721", "查找正文 (Ctrl+F)");
    private readonly Button _copy = ToolButton("\uE8C8", "复制正文");
    private readonly Button _save = ToolButton("\uE74E", "将这篇笔记导出为 Markdown");
    private readonly TextBlock _feedback = Detail().Live().Centered();
    private readonly TextBox _find = SearchBox("查找正文");
    private readonly Button _previous = ToolButton("\uE70E", "上一处 (Shift+Enter)");
    private readonly Button _next = ToolButton("\uE70D", "下一处 (Enter)");
    private readonly TextBlock _count = Detail().Live().Centered();
    private readonly Grid _findBar;
    private TextBlock? _body;
    private const int MatchGroupSize = 128;
    private CancellationTokenSource? _findRequest;
    private string _matchQuery = "";
    private List<int> _matchGroups = [];
    private int _matchCount;
    private int _match;

    private static TextBox SearchBox(string label) => new TextBox
    {
        PlaceholderText = label, MaxLength = 256, MinWidth = 0,
        IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
    }.Named(label);

    private static Button ToolButton(string icon, string label) => new Button
    {
        Content = Glyph(icon, 16), Style = Style("SubtleButtonStyle"), Padding = new Thickness(9, 6, 9, 6)
    }.Named(label).Tip(label);

    private static Flyout ExportMenu(bool canIncludeImages, Func<bool> canGroup, Action<bool, bool> export)
    {
        var menu = new Flyout();
        var images = new CheckBox { Content = "连同图片", MinWidth = 0 }
            .Tip("每篇笔记保存到独立文件夹，重复引用的图片只保存一次");
        var folders = new CheckBox { Content = "按云端文件夹归类", MinWidth = 0 }
            .Tip("按直属文件夹归类，未分类笔记保存在所选目录。同名文件夹自动编号。");
        var save = new Button
        {
            Content = "导出 Markdown", Style = Style("AccentButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        images.Visibility = canIncludeImages ? Visibility.Visible : Visibility.Collapsed;
        menu.Content = Stack(4, images, folders, save);
        menu.Opening += (_, _) =>
        {
            images.IsChecked = folders.IsChecked = false;
            folders.Visibility = canGroup() ? Visibility.Visible : Visibility.Collapsed;
        };
        save.Click += (_, _) =>
        {
            menu.Hide();
            export(images.IsChecked == true, folders.IsChecked == true);
        };
        return menu;
    }

    private Grid CreateReadingTools()
    {
        _search.Click += (_, _) => OpenFind();
        _copy.Click += (_, _) =>
        {
            if (_model.Note is { Text: { } text } note) Copy(note, text, "已复制正文");
        };
        _save.Visibility = _model.CanExportNotes ? Visibility.Visible : Visibility.Collapsed;
        _save.Click += (_, _) =>
        {
            if (_save.Flyout == null) ExportCurrentNote(_model.Note, false, false);
        };
        var tools = Columns(4, [Auto, Star, Auto], _back, _feedback, Inline(2, _search, _copy, _save));
        tools.Margin = new Thickness(0, 0, 0, 8);
        return tools;
    }

    private void ExportCurrentNote(CloudLibraryViewModel.NoteDetail? note, bool includeImages, bool byFolder)
    {
        if (IsCurrent && !_selecting && note?.Text != null && ReferenceEquals(note, _model.Note))
            _model.ExportNotes(_page, [note.Item], includeImages: includeImages, byFolder: byFolder);
    }

    private void ResetReadingTools(CloudLibraryViewModel.NoteDetail? note)
    {
        _body = null;
        _noteRuns.Clear();
        _feedback.Text = "";
        _search.IsEnabled = _copy.IsEnabled = !string.IsNullOrWhiteSpace(note?.Text);
        _save.IsEnabled = note?.Text != null;
        var canIncludeImages = _model.CanExportNoteArchives && note?.Images is { Count: > 0 };
        var canGroup = _model.CanGroupNotes && note?.Item.Note?.FolderId is { Length: > 0 };
        _save.Flyout = canIncludeImages || canGroup
            ? ExportMenu(canIncludeImages, () => canGroup, (images, folders) => ExportCurrentNote(note, images, folders))
            : null;
        CloseFind(focus: false);
    }

    private void EnableCopy(TextBlock block, CloudLibraryViewModel.NoteDetail note)
    {
        block.IsTextSelectionEnabled = true;
        var copy = new MenuFlyoutItem { Text = "复制" };
        copy.Click += (_, _) => Copy(note, block.SelectedText, "已复制所选文字");
        var all = new MenuFlyoutItem { Text = "全选" };
        all.Click += (_, _) => block.SelectAll();
        var menu = new MenuFlyout { Items = { copy, all } };
        menu.Opening += (_, _) => copy.IsEnabled = block.SelectedText.Length != 0;
        block.ContextFlyout = menu;
        block.SelectionFlyout = menu;
        block.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (VirtualKey.C or VirtualKey.Insert) || !Down(VirtualKey.Control)) return;
            args.Handled = true;
            Copy(note, block.SelectedText, "已复制所选文字");
        };
    }

    private void Copy(CloudLibraryViewModel.NoteDetail note, string text, string message)
    {
        if (!IsCurrent || text.Length == 0 || !_model.CanUseNoteDetail(note)) return;
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            var options = new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false };
            if (Clipboard.SetContentWithOptions(data, options))
            {
                _feedback.Text = message;
                return;
            }
        }
        catch (Exception)
        {
            // 剪贴板可能被其他应用占用，禁止回退到允许漫游的写入方式。
        }
        _feedback.Text = "复制失败，请重试。";
    }

    private Grid CreateFindBar()
    {
        _find.TextChanged += FindMatches;
        _find.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            MoveMatch(Down(VirtualKey.Shift) ? -1 : 1);
        };
        _previous.Click += (_, _) => MoveMatch(-1);
        _next.Click += (_, _) => MoveMatch(1);
        var close = ToolButton("\uE711", "关闭查找 (Esc)").OnClick((_, _) => CloseFind());
        var bar = Columns(6, [Star, Auto, Auto], _find, _count, Inline(2, _previous, _next, close));
        bar.Margin = new Thickness(0, 0, 0, 8);
        return bar;
    }

    private static bool Down(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void OnReaderKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!IsCurrent || _model.IsBusy || _selecting) return;
        if (args.Key == VirtualKey.F && Down(VirtualKey.Control))
        {
            args.Handled = true;
            if (_body != null) OpenFind();
            else if (_browser.Visibility == Visibility.Visible)
            {
                _filter.Focus(FocusState.Programmatic);
                _filter.SelectAll();
            }
        }
        else if (args.Key == VirtualKey.F3 && _findBar.Visibility == Visibility.Visible)
        {
            args.Handled = true;
            MoveMatch(Down(VirtualKey.Shift) ? -1 : 1);
        }
    }

    private void OpenFind()
    {
        if (!IsCurrent || _model.IsBusy || _body == null) return;
        _findBar.Visibility = Visibility.Visible;
        var selected = _body.SelectedText;
        if (selected.Length is > 0 and <= 256 && !selected.AsSpan().ContainsAny('\r', '\n'))
            _find.Text = selected;
        _find.Focus(FocusState.Programmatic);
        _find.SelectAll();
    }

    private void CloseFind(bool focus = true)
    {
        _findBar.Visibility = Visibility.Collapsed;
        _find.Text = "";
        ClearMatches();
        if (focus) _document.Focus(FocusState.Programmatic);
    }

    private void ClearMatches()
    {
        _findRequest?.Cancel();
        _findRequest = null;
        _matchQuery = "";
        _matchGroups = [];
        _matchCount = 0;
        _count.Text = "";
        _previous.IsEnabled = _next.IsEnabled = false;
        _body?.TextHighlighters.Clear();
    }

    private void LocateFilterMatch()
    {
        var query = _filter.Text.Trim();
        if (query.Length == 0 || _model.Note?.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) != true)
            return;
        _findBar.Visibility = Visibility.Visible;
        _find.Text = query;
    }

    private async void FindMatches(object sender, TextChangedEventArgs args)
    {
        ClearMatches();
        var query = _find.Text;
        if (!IsCurrent || _body == null || _model.Note?.Text is not { } text || query.Length == 0) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_viewToken);
        _findRequest = request;
        try
        {
            var matches = await Task.Run(() => IndexMatches(text, query, request.Token), request.Token);
            if (request.IsCancellationRequested || !IsCurrent || _find.Text != query) return;
            _matchQuery = query;
            (_matchCount, _matchGroups) = matches;
            _previous.IsEnabled = _next.IsEnabled = _matchCount > 1;
            _match = 0;
            if (_matchCount == 0) _count.Text = "未找到";
            else MoveMatch(0);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (_findRequest == request) _findRequest = null;
        }
    }

    // 高频单字可能命中数百万处，每组只保留第一个位置，定位时在组内向前查找。
    private static (int Count, List<int> Groups) IndexMatches(string text, string query, CancellationToken token)
    {
        var groups = new List<int>();
        int count = 0;
        for (var offset = 0; offset < text.Length;)
        {
            token.ThrowIfCancellationRequested();
            var index = text.IndexOf(query, offset, StringComparison.OrdinalIgnoreCase);
            if (index < 0) break;
            if (count % MatchGroupSize == 0) groups.Add(index);
            count++;
            offset = index + query.Length;
        }
        return (count, groups);
    }

    private void MoveMatch(int delta)
    {
        if (!IsCurrent || _body is not { } body || _model.Note?.Text is not { } text ||
            _matchCount == 0 || _matchQuery != _find.Text) return;
        int target = _match = (_match + delta + _matchCount) % _matchCount;
        _count.Text = $"{target + 1}/{_matchCount}";
        var query = _find.Text;
        var groups = _matchGroups;
        int position = groups[target / MatchGroupSize];
        for (var i = 0; i < target % MatchGroupSize; i++)
            position = text.IndexOf(query, position + query.Length, StringComparison.OrdinalIgnoreCase);
        Highlight(body, position, query.Length);
        body.DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsCurrent || !ReferenceEquals(body, _body) || groups != _matchGroups || target != _match) return;
            _document.UpdateLayout();
            if (!body.IsLoaded) return;
            var pointer = NotePosition(position);
            if (pointer == null) return;
            var rect = pointer.GetCharacterRect(LogicalDirection.Forward);
            if (rect.Height > 0)
                body.StartBringIntoView(new BringIntoViewOptions
                {
                    TargetRect = rect, VerticalAlignmentRatio = 0.3, AnimationDesired = false
                });
        });
    }

    private static void Highlight(TextBlock label, int start, int length)
    {
        label.TextHighlighters.Clear();
        label.TextHighlighters.Add(new TextHighlighter
        {
            Background = Brush("AccentFillColorDefaultBrush"),
            Foreground = Brush("TextOnAccentFillColorPrimaryBrush"),
            Ranges = { new TextRange { StartIndex = start, Length = length } }
        });
    }
}
