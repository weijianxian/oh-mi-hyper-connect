using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Cloud;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class CloudMediaBar
{
    private readonly Flyout _galleryOptions = new();
    private readonly Button _gallerySearch = new Button { Content = "智能搜索" }
        .Named("相册智能搜索").Tip("按地点、时间、分类或相册名搜索");
    private CancellationTokenSource? _suggestionRequest;

    private FrameworkElement CreateGallerySearchButton()
    {
        _gallerySearch.Flyout = _galleryOptions;
        _galleryOptions.Opening += (_, _) => _galleryOptions.Content = GallerySearchEditor();
        _galleryOptions.Closing += (_, _) => CancelSuggestions();
        _galleryOptions.Closed += (_, _) => _galleryOptions.Content = null;
        var buttons = Inline(4, CreateGalleryDatesButton(), _gallerySearch);
        buttons.Unloaded += (_, _) => CloseGallerySearch();
        return buttons;
    }

    private void UpdateGallerySearch()
    {
        var available = _model.SupportsGallerySearch && _list != null;
        var dates = _model.SupportsGalleryDates && _list != null;
        if (_model.IsBusy || _browse.Visibility == Visibility.Collapsed || !available && !dates)
            CloseGallerySearch();
        _gallerySearch.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        _gallerySearch.IsEnabled = _model.IsIdle;
        _galleryDates.Visibility = dates ? Visibility.Visible : Visibility.Collapsed;
        _galleryDates.IsEnabled = _model.IsIdle;
        _search.Tip(dates ? "按名称或东八区日期范围跨页查找" : "跨页查找");
    }

    private void CloseGallerySearch()
    {
        CancelSuggestions();
        _galleryOptions.Hide();
        CancelGalleryDates();
        _dateOptions.Hide();
    }

    private void CancelSuggestions()
    {
        var request = _suggestionRequest;
        _suggestionRequest = null;
        request?.Cancel();
    }

    private FrameworkElement GallerySearchEditor()
    {
        var page = _model.Page;
        var view = _model.ViewToken;
        var query = new TextBox
        {
            PlaceholderText = "地点、时间、分类或相册名",
            MaxLength = CloudLibrary.GalleryQueryLimit,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false
        }.Named("相册智能搜索关键词");
        var submit = new Button { Content = "搜索", IsEnabled = false, Style = Style("AccentButtonStyle") };
        var status = Detail().Live();
        var suggestions = ItemList.Create<CloudGallerySuggestion>([], "相册搜索候选", SuggestionRow,
            Math.Clamp(View.XamlRoot.Size.Height - 216, 96, 336));
        suggestions.Visibility = Visibility.Collapsed;
        suggestions.IsItemClickEnabled = true;
        var content = Stack(8, Heading("相册智能搜索"), Columns(8, [Star, Auto], query, submit), status, suggestions);
        content.Width = Math.Clamp(View.XamlRoot.Size.Width - 96, 212, 360);
        content.Loaded += (_, _) => query.Focus(FocusState.Programmatic);
        query.TextChanged += (_, _) =>
        {
            if (!Current()) return;
            CancelSuggestions();
            ClearCandidates();
            submit.Content = "搜索";
            submit.IsEnabled = !string.IsNullOrWhiteSpace(query.Text);
        };
        query.KeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            await SubmitAsync();
        };
        submit.Click += async (_, _) =>
        {
            if (!Current()) return;
            if (_suggestionRequest == null)
            {
                await SubmitAsync();
                return;
            }
            CancelSuggestions();
            submit.Content = "搜索";
            status.Text = "已取消搜索。";
        };
        suggestions.ItemClick += (_, args) =>
        {
            if (!Current() || _suggestionRequest != null || args.ClickedItem is not CloudGallerySuggestion selected ||
                !suggestions.Items.OfType<CloudGallerySuggestion>().Any(item => ReferenceEquals(item, selected))) return;
            _galleryOptions.Hide();
            _model.SearchGallery(selected);
        };
        return content;

        bool Current() => !view.IsCancellationRequested && ReferenceEquals(_model.Page, page) &&
            ReferenceEquals(_galleryOptions.Content, content) && _model.IsIdle;

        void ClearCandidates()
        {
            suggestions.ItemsSource = null;
            suggestions.Visibility = Visibility.Collapsed;
            status.Text = "";
        }

        async Task SubmitAsync()
        {
            var keyword = query.Text.Trim();
            if (!Current() || keyword.Length == 0 || _suggestionRequest != null) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(view);
            _suggestionRequest = request;
            ClearCandidates();
            submit.Content = "取消";
            status.Text = "正在获取候选…";
            try
            {
                var result = await _model.GetGallerySuggestionsAsync(keyword, request.Token);
                if (!Current() || request.IsCancellationRequested) return;
                status.Text = result.Message;
                suggestions.ItemsSource = result.Items;
                if (result.Items.Count > 0) suggestions.Visibility = Visibility.Visible;
            }
            finally
            {
                if (_suggestionRequest == request)
                {
                    _suggestionRequest = null;
                    if (Current()) submit.Content = "搜索";
                }
            }
        }
    }

    private static FrameworkElement SuggestionRow(CloudGallerySuggestion suggestion)
    {
        var title = new TextBlock { Text = suggestion.Title, TextTrimming = TextTrimming.CharacterEllipsis }
            .Tip(suggestion.Title);
        var detail = suggestion.Count is { } count ? $"{suggestion.Category} · {count} 项" : suggestion.Category;
        return Columns(8, [Star, Auto], title.Centered(), Detail(detail).Centered())
            .Named($"{suggestion.Title}，{detail}");
    }
}
