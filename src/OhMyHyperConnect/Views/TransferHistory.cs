using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class TransferHistory(MainViewModel model, RoutedEventHandler openFolder)
{
    internal Grid All()
    {
        var empty = Stack(16,
            Glyph("\uE81C", 36).Themed(static icon => icon.Foreground = Brush("TextFillColorSecondaryBrush")),
            new TextBlock
            {
                Text = "本次会话暂无传输记录",
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            }.Themed(static text => text.Foreground = Brush("TextFillColorSecondaryBrush")));
        return new Grid
        {
            Children =
            {
                ItemList.Create(model.Transfers, "本次登录期间的传输记录", TransferCard)
                    .VisibleWhen(model, nameof(model.HasTransfers)),
                empty.Centered().VisibleWhen(model, nameof(model.HasNoTransfers))
            }
        };
    }

    internal StackPanel ForCurrentDevice() =>
        ItemList.Cards(8, model, nameof(model.DeviceTransfers), () => model.DeviceTransfers, TransferCard);

    internal StackPanel Recent(RoutedEventHandler showHistory) =>
        Stack(8,
            Columns(0, [Star, Auto],
                Heading("最近传输"),
                new HyperlinkButton { Content = "查看全部" }.OnClick(showHistory)),
            ItemList.Cards(8, model, nameof(model.RecentTransfers), () => model.RecentTransfers, TransferCard))
            .VisibleWhen(model, nameof(model.HasTransfers));

    private Border TransferCard(TransferItemViewModel item)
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
                new Button { Content = "打开文件夹", Tag = item.Destination }.OnClick(openFolder)
                    .Tip(item.Destination ?? string.Empty)
                    .VisibleWhen(item, nameof(item.Received))
            }
        };
        return Card(Stack(8,
            Columns(12, [Auto, Star, Auto], Glyph(item.Glyph, 20), summary.Centered(), actions.Centered()),
            new ProgressBar().Named(item.Title)
                .Bind(ProgressBar.ValueProperty, item, nameof(item.Percent))
                .Bind(ProgressBar.IsIndeterminateProperty, item, nameof(item.Indeterminate))
                .VisibleWhen(item, nameof(item.IsActive)),
            Columns(8, [Star, Auto],
                Detail().Bind(TextBlock.TextProperty, item, nameof(item.Status)).Live(),
                Detail().Bind(TextBlock.TextProperty, item, nameof(item.ProgressText))),
            new TextBlock { TextWrapping = TextWrapping.Wrap }
                .Bind(TextBlock.TextProperty, item, nameof(item.Error))
                .VisibleWhen(item, nameof(item.Failed))
                .Themed(static text => text.Foreground = Brush("SystemFillColorCriticalBrush"))));
    }
}
