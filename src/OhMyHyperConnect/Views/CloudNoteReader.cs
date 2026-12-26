using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class CloudNoteReader
{
    private readonly CloudLibraryViewModel _model;
    private readonly CloudServicePage _page;
    private readonly CancellationToken _viewToken;
    private readonly ListView _list;
    private readonly Grid _browser;
    private readonly Button _back = new Button
    {
        Content = Inline(8, Glyph("\uE72B", 16), new TextBlock { Text = "笔记列表" }),
        Style = Style("SubtleButtonStyle")
    }.Named("返回笔记列表").Tip("返回笔记列表 (Alt+←)");
    private readonly ScrollViewer _document = new ScrollViewer
    {
        IsTabStop = true,
        HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    }.Named("笔记正文");
    private readonly Grid _detail;
    private bool _wide;

    internal Grid View { get; }
    private bool IsCurrent => !_viewToken.IsCancellationRequested && ReferenceEquals(_model.Page, _page);

    internal CloudNoteReader(CloudLibraryViewModel model, CloudServicePage page)
    {
        _model = model;
        _page = page;
        _viewToken = model.ViewToken;
        _filter.Text = model.NoteOptions.Query;
        _list = ItemList.Create(model.NoteOptions.Apply(page), "笔记", Row)
            .Bind(Control.IsEnabledProperty, model, nameof(model.IsIdle));
        _list.SelectionMode = ListViewSelectionMode.Single;
        _list.SingleSelectionFollowsFocus = false;
        _list.IsItemClickEnabled = true;
        _list.SelectionChanged += (_, _) =>
        {
            if (_changingList) return;
            if (_selecting) UpdateSelection();
            else ReadSelection();
        };
        _list.ItemClick += (_, args) =>
        {
            if (_selecting || _changingList) return;
            // 返回后保留了选中行，再次点击同一行不会触发 SelectionChanged。
            if (ReferenceEquals(args.ClickedItem, _list.SelectedItem)) ReadSelection();
            else _list.SelectedItem = args.ClickedItem;
        };
        _list.PreviewKeyDown += (_, args) =>
        {
            if (_selecting || _wide || args.Key is not (VirtualKey.Enter or VirtualKey.Space) ||
                args.OriginalSource is not ListViewItem row) return;
            args.Handled = true;
            _list.SelectedIndex = _list.IndexFromContainer(row);
            ReadSelection();
        };

        _browser = CreateBrowser();
        var paper = Card(_document);
        paper.Padding = new Thickness(0);
        _findBar = CreateFindBar();
        _detail = Rows([Auto, Auto, Star], CreateReadingTools(), _findBar, paper);
        _back.Click += (_, _) => Back();
        _back.KeyboardAccelerators.Add(new KeyboardAccelerator
        {
            Key = VirtualKey.Left, Modifiers = VirtualKeyModifiers.Menu, ScopeOwner = _detail
        });
        _detail.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (VirtualKey.Escape or VirtualKey.GoBack)) return;
            if (_findBar.Visibility == Visibility.Visible)
            {
                args.Handled = true;
                CloseFind();
                return;
            }
            if (_wide) return;
            args.Handled = true;
            Back();
        };

        View = Columns(0, [Star, Auto], _browser, _detail);
        View.PreviewKeyDown += OnReaderKeyDown;
        View.SizeChanged += (_, args) => Resize(args.NewSize.Width);
        View.Unloaded += (_, _) =>
        {
            ClearMatches();
            if (IsCurrent) model.CloseNote();
        };
        ShowNote();
    }

    private void Resize(double width)
    {
        if (width <= 0 || !IsCurrent) return;
        bool wide = width >= 640;
        if (wide == _wide) return;
        _wide = wide;
        _list.SingleSelectionFollowsFocus = wide && !_selecting;
        View.ColumnSpacing = wide ? 16 : 0;
        View.ColumnDefinitions[1].Width = wide ? new GridLength(2, GridUnitType.Star) : Auto;
        var focus = View.XamlRoot == null ? null : FocusManager.GetFocusedElement(View.XamlRoot);
        UpdatePanes();
        if (_selecting) return;
        if (!wide && _model.Note != null && focus is ListViewItem item && _list.IndexFromContainer(item) >= 0)
            _document.Focus(FocusState.Programmatic);
        if (wide && ReferenceEquals(focus, _back)) _list.DispatcherQueue.TryEnqueue(FocusSelection);
        ResumeSelection();
    }

    internal void ResumeSelection()
    {
        if (!IsCurrent || !_wide || _selecting || _model.IsBusy || _model.Note != null || _model.IsError) return;
        if (_list.SelectedIndex < 0 && _list.Items.Count != 0) _list.SelectedIndex = 0;
        else ReadSelection();
    }

    private void UpdatePanes()
    {
        bool reading = _model.Note != null;
        Grid.SetColumn(_detail, _wide ? 1 : 0);
        Grid.SetColumnSpan(_browser, _selecting && _wide ? 2 : 1);
        _browser.Visibility = _wide || !reading || _selecting ? Visibility.Visible : Visibility.Collapsed;
        _detail.Visibility = !_selecting && (_wide || reading) ? Visibility.Visible : Visibility.Collapsed;
        _back.Visibility = _wide ? Visibility.Collapsed : Visibility.Visible;
        _document.Padding = _wide ? new Thickness(28, 24, 28, 40) : new Thickness(18, 16, 18, 32);
    }

    private void ReadSelection()
    {
        if (!IsCurrent || _model.IsBusy || _selecting || _changingList) return;
        if (_list.SelectedItem is not CloudServiceItem item) _model.CloseNote();
        else if (!ReferenceEquals(item, _model.Note?.Item)) _model.Open(item);
    }

    private void Back()
    {
        if (_wide || !IsCurrent || _model.IsBusy) return;
        _model.CloseNote();
        _list.DispatcherQueue.TryEnqueue(FocusSelection);
    }

    private void FocusSelection()
    {
        if (!IsCurrent || _browser.Visibility != Visibility.Visible || _model.IsBusy) return;
        if (_list.SelectedItem != null) _list.ScrollIntoView(_list.SelectedItem);
        _list.UpdateLayout();
        if (_list.SelectedIndex >= 0 && _list.ContainerFromIndex(_list.SelectedIndex) is ListViewItem row)
            row.Focus(FocusState.Programmatic);
        else _list.Focus(FocusState.Programmatic);
    }

    internal void ShowNote()
    {
        var note = _model.Note;
        // 验证后同一 ID 可能已变更文件夹或标题，不能重新打开筛选范围外的正文。
        if (IsCurrent && note != null && !_list.Items.Cast<CloudServiceItem>().Any(item => ReferenceEquals(item, note.Item)))
        {
            _model.CloseNote();
            note = null;
        }
        UpdatePanes();
        ResetReadingTools(note);
        if (note == null)
        {
            _document.Content = Detail("选择一篇笔记");
            return;
        }

        if (!_selecting && !ReferenceEquals(_list.SelectedItem, note.Item)) _list.SelectedItem = note.Item;
        _document.Content = Article(note);
        _document.ChangeView(null, 0, null, disableAnimation: true);
        if (!_wide && !_selecting && note.Text == null && note.Error == null) _document.Focus(FocusState.Programmatic);
        if (!_selecting && _body != null) LocateFilterMatch();
    }

    private StackPanel Article(CloudLibraryViewModel.NoteDetail note)
    {
        var article = Stack(16);
        article.MaxWidth = 680;
        var metadata = NoteMetadata(note.Item, CloudLibraryView.Metadata(note.Item));
        if (metadata.Length > 0) article.Children.Add(Detail(metadata));
        var title = note.Item.Name;
        var text = note.Text;
        var content = text.AsSpan().TrimStart();
        int end = content.IndexOfAny('\r', '\n');
        var firstLine = (end < 0 ? content : content[..end]).TrimEnd();
        bool repeatsTitle = firstLine.SequenceEqual(title);
        bool shortened = title.Length > 1 && title.EndsWith('…') &&
            firstLine.StartsWith(title.AsSpan(0, title.Length - 1), StringComparison.Ordinal);
        if (!repeatsTitle && !shortened)
        {
            var heading = Heading(title);
            heading.Style = Style("SubtitleTextBlockStyle");
            EnableCopy(heading, note);
            article.Children.Add(heading);
        }
        if (note.Error != null)
        {
            var verify = _model.VerifyInNote;
            article.Children.Add(new InfoBar
            {
                IsClosable = false, IsOpen = true, Message = note.Error,
                Severity = verify ? InfoBarSeverity.Informational : InfoBarSeverity.Error,
                ActionButton = verify
                    ? new Button { Content = "验证设备" }.OnClick((_, _) => _model.VerifyDevice())
                    : new Button { Content = "重试" }.OnClick((_, _) => _model.Open(note.Item))
            });
        }
        else if (text == null)
        {
            article.Children.Add(Inline(10, new ProgressRing { Width = 20, Height = 20, IsActive = true },
                Detail("正在加载笔记…").Live().Centered()));
        }
        else if (string.IsNullOrWhiteSpace(text))
        {
            article.Children.Add(Detail("这篇笔记没有文字内容。").Live());
        }
        else
        {
            // 标题可能取自正文首行。保留原始换行和缩进，整篇用同一个可选文本块。
            var body = new TextBlock
            {
                FontSize = 16, LineHeight = 28, TextWrapping = TextWrapping.Wrap
            };
            int titleEnd = repeatsTitle || shortened ? text.Length - content.Length + firstLine.Length : 0;
            SetNoteBody(body, note, text, titleEnd);
            EnableCopy(body, note);
            _body = body;
            article.Children.Add(body);
        }
        return article;
    }

    private FrameworkElement Row(CloudServiceItem item)
    {
        var title = new TextBlock
        {
            Text = item.Name, Style = Style("BodyStrongTextBlockStyle"),
            MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis
        }.Tip(item.Name);
        HighlightFilter(title);
        var row = Stack(4, item.Note?.PinnedAt != null
            ? Columns(6, [Auto, Star], Detail("置顶").Centered(), title) : title);
        row.Padding = new Thickness(12, 6, 12, 6);
        var summary = item.Description;
        if (summary?.StartsWith(item.Name + " ", StringComparison.Ordinal) == true)
            summary = summary[item.Name.Length..].TrimStart();
        if (!string.IsNullOrWhiteSpace(summary) && summary != item.Name)
        {
            var preview = Detail(summary);
            preview.FontSize = 13;
            preview.MaxLines = 2;
            preview.TextTrimming = TextTrimming.CharacterEllipsis;
            HighlightFilter(preview);
            row.Children.Add(preview);
        }
        var created = _model.NoteOptions.ByCreated ? item.Note?.Created : null;
        var time = created?.ToLocalTime().ToString("yyyy/M/d HH:mm") ?? CloudLibraryView.Metadata(item);
        var caption = Detail(time);
        if (time.Length > 0) caption.Tip($"{(created.HasValue ? "创建时间" : "修改时间")} {time}");
        if (item.Note is { } note)
        {
            var folder = Detail(note.FolderName ?? "未分类");
            folder.MaxLines = 1;
            folder.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(Columns(6, [Star, Auto], folder.Tip(folder.Text), caption));
        }
        else if (time.Length > 0) row.Children.Add(caption);
        var metadata = NoteMetadata(item, time);
        return row.Named(metadata.Length == 0 ? item.Name : $"{item.Name} · {metadata}");
    }

    private static string NoteMetadata(CloudServiceItem item, string time)
    {
        var fields = new List<string>();
        if (item.Note?.PinnedAt != null) fields.Add("置顶");
        if (item.Note is { } note) fields.Add(note.FolderName ?? "未分类");
        if (time.Length > 0) fields.Add(time);
        return string.Join(" · ", fields);
    }
}
