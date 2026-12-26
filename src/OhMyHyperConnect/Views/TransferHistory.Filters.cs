using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class TransferHistory
{
    internal Grid All(out Action<TransferItemViewModel, CancellationToken> revealRecord)
    {
        var search = new TextBox
        {
            PlaceholderText = "搜索文件名或设备名",
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
            MaxLength = 256,
            MinWidth = 0
        }.Named("搜索文件名或设备名");
        var direction = new ComboBox
        {
            Items = { "全部方向", "发送", "接收" }, SelectedIndex = 0, MinWidth = 108
        }.Named("传输方向");
        var result = new ComboBox
        {
            Items = { "全部结果", "进行中", "已完成", "已拒绝", "已取消", "失败" },
            SelectedIndex = 0, MinWidth = 108
        }.Named("传输结果");
        var clear = new Button
        {
            Content = "清空已结束记录", IsEnabled = false
        }.Named("清空本次登录的所有已结束记录").Tip("清空本次登录的所有已结束记录");
        var options = Inline(8, direction, result);
        var filters = Columns(8, [Star, Auto, Auto], search, options, clear);
        filters.Margin = new Thickness(0, 0, 0, 12);
        filters.RowDefinitions.Add(new RowDefinition { Height = Auto });
        filters.RowDefinitions.Add(new RowDefinition { Height = Auto });
        filters.SizeChanged += (_, args) =>
        {
            bool narrow = args.NewSize.Width < 544;
            Grid.SetColumnSpan(search, narrow ? 2 : 1);
            Grid.SetRow(options, narrow ? 1 : 0);
            Grid.SetColumn(options, narrow ? 0 : 1);
            Grid.SetColumnSpan(options, narrow ? 3 : 1);
            filters.RowSpacing = narrow ? 8 : 0;
        };

        var empty = new TextBlock { TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap }
            .Themed(static text => text.Foreground = Brush("TextFillColorSecondaryBrush")).Live();
        var placeholder = Stack(16,
            Glyph("\uE81C", 36).Themed(static icon => icon.Foreground = Brush("TextFillColorSecondaryBrush")),
            empty).Centered();
        var list = ItemList.Create(model.Transfers, "本次登录期间的传输记录", FullRecord);
        var view = Rows([Auto, Auto, Star], filters, _removalFeedback, new Grid { Children = { list, placeholder } });
        var active = new HashSet<TransferItemViewModel>();
        TransferItemViewModel[]? filtered = null;
        var timer = view.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(160);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Apply();
        search.TextChanged += (_, _) =>
        {
            if (search.Text.Trim().Length != 0) clear.Visibility = Visibility.Collapsed;
            timer.Stop();
            if (view.IsLoaded) timer.Start();
        };
        clear.Click += async (_, _) =>
        {
            Apply();
            if (filtered == null && clear.IsEnabled) await RemoveHistoryAsync(clear, null);
        };
        direction.SelectionChanged += (_, _) => Apply();
        result.SelectionChanged += (_, _) => Apply();
        view.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (view.Visibility == Visibility.Collapsed) CancelRemoval();
        });
        view.Loaded += (_, _) =>
        {
            model.Transfers.CollectionChanged += RecordsChanged;
            model.PropertyChanged += AccountChanged;
            Refresh();
        };
        view.Unloaded += (_, _) =>
        {
            model.Transfers.CollectionChanged -= RecordsChanged;
            model.PropertyChanged -= AccountChanged;
            CancelRemoval();
            StopObserving();
            timer.Stop();
            list.ItemsSource = model.Transfers;
            filtered = null;
        };
        revealRecord = BindRecordNavigation(list, search, direction, result, Apply);
        return view;

        void StopObserving()
        {
            foreach (var item in active) item.PropertyChanged -= ProgressChanged;
            active.Clear();
        }

        void AccountChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (!model.IsSignedIn || model.IsChangingAccount) CancelRemoval();
        }

        void RecordsChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            // 仅移除终态行。批量清理时保持正在传输的订阅，避免逐条遍历整个列表。
            if (args.Action == NotifyCollectionChangedAction.Remove && model.HasTransfers) Apply();
            else Refresh();
        }

        void Refresh()
        {
            StopObserving();
            foreach (var item in model.Transfers.Where(item => item.IsActive))
            {
                active.Add(item);
                item.PropertyChanged += ProgressChanged;
            }
            if (!model.HasTransfers)
            {
                search.Text = "";
                direction.SelectedIndex = result.SelectedIndex = 0;
            }
            Apply();
        }

        // 结束时结果和实际保存名才确定。普通进度更新保留虚拟化列表和展开状态。
        void ProgressChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (sender is not TransferItemViewModel { IsActive: false } item) return;
            item.PropertyChanged -= ProgressChanged;
            active.Remove(item);
            Apply();
        }

        void Apply()
        {
            timer.Stop();
            var query = search.Text.Trim();
            TransferDirection? selected = direction.SelectedIndex switch
            {
                1 => TransferDirection.Send,
                2 => TransferDirection.Receive,
                _ => null
            };
            var outcome = result.SelectedIndex;
            if (query.Length == 0 && selected == null && outcome <= 0)
            {
                if (filtered != null) list.ItemsSource = model.Transfers;
                filtered = null;
            }
            else
            {
                var matches = model.Transfers.Where(item => (selected == null || item.Direction == selected) &&
                    MatchesResult(item, outcome) && item.Matches(query)).ToArray();
                if (filtered == null || !filtered.SequenceEqual(matches))
                {
                    filtered = matches;
                    list.ItemsSource = matches;
                }
            }
            bool any = (filtered?.Length ?? model.Transfers.Count) > 0;
            clear.Visibility = filtered == null ? Visibility.Visible : Visibility.Collapsed;
            clear.IsEnabled = active.Count < model.Transfers.Count;
            filters.Visibility = model.HasTransfers ? Visibility.Visible : Visibility.Collapsed;
            list.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            placeholder.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            empty.Text = model.HasTransfers ? "没有匹配的传输记录" : "本次会话暂无传输记录";
        }
    }

    private static bool MatchesResult(TransferItemViewModel item, int index) => index switch
    {
        1 => item.IsActive,
        2 => item.Phase == TransferPhase.Completed,
        3 => item.Phase == TransferPhase.Declined,
        4 => item.Phase == TransferPhase.Cancelled,
        5 => item.Phase == TransferPhase.Failed,
        _ => true
    };
}
