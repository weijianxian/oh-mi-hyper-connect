using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed partial class TransferHistory(MainViewModel model, RoutedEventHandler openFolder,
    Func<TransferHistory.SendRequest, Task> sendFromHistory,
    Func<ContentDialog, CancellationToken, Task<ContentDialogResult>> showDialog, CancellationToken lifetime)
{
    internal StackPanel ForCurrentDevice() =>
        ItemList.Cards(8, model, nameof(model.DeviceTransfers), () => model.DeviceTransfers, TransferCard);

    internal StackPanel Recent(HyperlinkButton showHistory) =>
        Stack(8,
            Columns(0, [Star, Auto], Heading("最近传输"), showHistory),
            ItemList.Cards(8, model, nameof(model.RecentTransfers), () => model.RecentTransfers, TransferCard))
            .VisibleWhen(model, nameof(model.HasTransfers));

    private Border TransferCard(TransferItemViewModel item) => Card(Summary(item));

    private StackPanel Summary(TransferItemViewModel item, Button? remove = null)
    {
        var summary = Stack(2,
            new TextBlock
            {
                Text = item.Title,
                Style = Style("BodyStrongTextBlockStyle"),
                TextTrimming = TextTrimming.CharacterEllipsis
            }.Tip(item.Title),
            new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis }
                .Bind(TextBlock.TextProperty, item, nameof(item.FileDescription))
                .Bind(ToolTipService.ToolTipProperty, item, nameof(item.FileDescription))
                .Themed(static text => text.Foreground = Brush("TextFillColorSecondaryBrush")));
        var actions = new Grid
        {
            Children =
            {
                new Button { Content = "取消", Command = item.CancelCommand }
                    .VisibleWhen(item, nameof(item.IsActive)),
                new Button { Content = "打开文件夹", Tag = item }.OnClick(openFolder)
                    .Tip(item.Destination ?? string.Empty)
                    .VisibleWhen(item, nameof(item.Received))
            }
        };
        if (item.Direction == TransferDirection.Send) AddSendAgainButton(actions, item);
        var content = Stack(8,
            Columns(12, [Auto, Star, Auto], Glyph(item.Glyph, 20), summary.Centered(), actions.Centered()),
            new ProgressBar().Named(item.Title)
                .Bind(ProgressBar.ValueProperty, item, nameof(item.Percent))
                .Bind(ProgressBar.IsIndeterminateProperty, item, nameof(item.Indeterminate))
                .VisibleWhen(item, nameof(item.IsActive)),
            Columns(8, [Star, Auto],
                Detail().Bind(TextBlock.TextProperty, item, nameof(item.Status)).Live(),
                Detail().Bind(TextBlock.TextProperty, item, remove != null ? nameof(item.HistoryProgress) : nameof(item.ProgressText))),
            new TextBlock { TextWrapping = TextWrapping.Wrap }
                .Bind(TextBlock.TextProperty, item, nameof(item.Error))
                .VisibleWhen(item, nameof(item.Failed))
                .Themed(static text => text.Foreground = Brush("SystemFillColorCriticalBrush")));
        if (remove != null)
            content.Children.Add(Columns(8, [Star, Auto],
                Detail().Bind(TextBlock.TextProperty, item, nameof(item.Timing)).Centered(), remove));
        return content;
    }
}
