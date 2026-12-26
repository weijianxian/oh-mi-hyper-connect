using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class CloudNoteReader
{
    private readonly CloudLibraryViewModel _model;
    private readonly CloudServicePage _page;
    private readonly CancellationToken _viewToken;
    private readonly ListView _list;
    private readonly Button _back = new Button
    {
        Content = Inline(8, Glyph("\uE72B", 16), new TextBlock { Text = "笔记列表" }),
        Style = Style("SubtleButtonStyle"),
        Margin = new Thickness(0, 0, 0, 8)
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
        _list = ItemList.Create(page.Items, "笔记", Row)
            .Bind(Control.IsEnabledProperty, model, nameof(model.IsIdle));
        _list.SelectionMode = ListViewSelectionMode.Single;
        _list.SingleSelectionFollowsFocus = false;
        _list.IsItemClickEnabled = true;
        _list.SelectionChanged += (_, _) => ReadSelection();
        _list.ItemClick += (_, args) =>
        {
            // 返回后保留了选中行，再次点击同一行不会触发 SelectionChanged。
            if (ReferenceEquals(args.ClickedItem, _list.SelectedItem)) ReadSelection();
            else _list.SelectedItem = args.ClickedItem;
        };
        _list.PreviewKeyDown += (_, args) =>
        {
            if (_wide || args.Key is not (VirtualKey.Enter or VirtualKey.Space) ||
                args.OriginalSource is not ListViewItem row) return;
            args.Handled = true;
            _list.SelectedIndex = _list.IndexFromContainer(row);
            ReadSelection();
        };

        var paper = Card(_document);
        paper.Padding = new Thickness(0);
        _detail = Rows([Auto, Star], _back, paper);
        _back.Click += (_, _) => Back();
        _back.KeyboardAccelerators.Add(new KeyboardAccelerator
        {
            Key = VirtualKey.Left, Modifiers = VirtualKeyModifiers.Menu, ScopeOwner = _detail
        });
        _detail.PreviewKeyDown += (_, args) =>
        {
            if (_wide || args.Key is not (VirtualKey.Escape or VirtualKey.GoBack)) return;
            args.Handled = true;
            Back();
        };

        View = Columns(0, [Star, Auto], _list, _detail);
        View.SizeChanged += (_, args) => Resize(args.NewSize.Width);
        View.Unloaded += (_, _) =>
        {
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
        _list.SingleSelectionFollowsFocus = wide;
        View.ColumnSpacing = wide ? 16 : 0;
        View.ColumnDefinitions[1].Width = wide ? new GridLength(2, GridUnitType.Star) : Auto;
        var focus = View.XamlRoot == null ? null : FocusManager.GetFocusedElement(View.XamlRoot);
        UpdatePanes();
        if (!wide && _model.Note != null && focus is ListViewItem item && _list.IndexFromContainer(item) >= 0)
            _document.Focus(FocusState.Programmatic);
        if (wide && ReferenceEquals(focus, _back)) _list.DispatcherQueue.TryEnqueue(FocusSelection);
        if (!wide || _model.Note != null || _model.IsError) return;
        if (_list.SelectedIndex < 0) _list.SelectedIndex = 0;
        else ReadSelection();
    }

    private void UpdatePanes()
    {
        bool reading = _model.Note != null;
        Grid.SetColumn(_detail, _wide ? 1 : 0);
        _list.Visibility = _wide || !reading ? Visibility.Visible : Visibility.Collapsed;
        _detail.Visibility = _wide || reading ? Visibility.Visible : Visibility.Collapsed;
        _back.Visibility = _wide ? Visibility.Collapsed : Visibility.Visible;
        _document.Padding = _wide ? new Thickness(28, 24, 28, 40) : new Thickness(18, 16, 18, 32);
    }

    private void ReadSelection()
    {
        if (!IsCurrent || _model.IsBusy) return;
        if (_list.SelectedItem is not CloudServiceItem item) _model.CloseNote();
        else if (!ReferenceEquals(item, _model.Note?.Item)) _model.Open(item);
    }

    private void Back()
    {
        if (_wide || !IsCurrent) return;
        _model.CloseNote();
        _list.DispatcherQueue.TryEnqueue(FocusSelection);
    }

    private void FocusSelection()
    {
        if (!IsCurrent || _list.Visibility != Visibility.Visible || _model.IsBusy) return;
        if (_list.SelectedItem != null) _list.ScrollIntoView(_list.SelectedItem);
        _list.UpdateLayout();
        if (_list.SelectedIndex >= 0 && _list.ContainerFromIndex(_list.SelectedIndex) is ListViewItem row)
            row.Focus(FocusState.Programmatic);
        else _list.Focus(FocusState.Programmatic);
    }

    internal void ShowNote()
    {
        UpdatePanes();
        var note = _model.Note;
        if (note == null)
        {
            _document.Content = Detail("选择一篇笔记");
            return;
        }

        if (!ReferenceEquals(_list.SelectedItem, note.Item)) _list.SelectedItem = note.Item;
        _document.Content = Article(note);
        _document.ChangeView(null, 0, null, disableAnimation: true);
        if (!_wide && note.Text == null && note.Error == null) _document.Focus(FocusState.Programmatic);
    }

    private StackPanel Article(CloudLibraryViewModel.NoteDetail note)
    {
        var article = Stack(16);
        article.MaxWidth = 680;
        var time = CloudLibraryView.Metadata(note.Item);
        if (time.Length > 0) article.Children.Add(Detail(time));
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
            heading.IsTextSelectionEnabled = true;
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
                FontSize = 16, LineHeight = 28, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            };
            if (repeatsTitle)
            {
                int titleEnd = text.Length - content.Length + firstLine.Length;
                body.Inlines.Add(new Run
                {
                    Text = text[..titleEnd], FontSize = 20, FontWeight = FontWeights.SemiBold
                });
                if (titleEnd < text.Length) body.Inlines.Add(new Run { Text = text[titleEnd..] });
            }
            else body.Text = text;
            article.Children.Add(body);
        }
        return article;
    }

    private static FrameworkElement Row(CloudServiceItem item)
    {
        var title = new TextBlock
        {
            Text = item.Name, Style = Style("BodyStrongTextBlockStyle"),
            MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis
        }.Tip(item.Name);
        var row = Stack(4, title);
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
            row.Children.Add(preview);
        }
        var time = CloudLibraryView.Metadata(item);
        if (time.Length > 0) row.Children.Add(Detail(time));
        return row.Named(item.Name);
    }
}
