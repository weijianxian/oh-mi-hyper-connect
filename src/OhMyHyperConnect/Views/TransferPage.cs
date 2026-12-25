using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal sealed class TransferPage
{
    private readonly MainViewModel _model;
    private readonly StackPanel _deviceLabel = Inline(16, Glyph("\uE772", 22),
        new TextBlock { Text = "发送到", Margin = new Thickness(0, 0, 12, 0) });

    internal ScrollViewer View { get; }
    internal Button SignInButton { get; }
    internal Button RefreshButton { get; }
    internal Button ChooseFilesButton { get; }
    internal Border DropOutline { get; } = new Border
    {
        IsHitTestVisible = false,
        Opacity = 0,
        BorderThickness = new Thickness(2),
        CornerRadius = (CornerRadius)Application.Current.Resources["OverlayCornerRadius"]
    }.Themed(static outline => outline.BorderBrush = Brush("AccentFillColorDefaultBrush"));

    internal TransferPage(MainViewModel model, TransferHistory history, RoutedEventHandler signIn,
        RoutedEventHandler chooseFiles, RoutedEventHandler showHistory)
    {
        _model = model;
        SignInButton = AccountView.SignIn(signIn);
        RefreshButton = DevicePicker.Refresh(model);
        ChooseFilesButton = new Button
        {
            Content = Inline(8, Glyph("\uE710", 14), new TextBlock { Text = "添加文件" })
        }.OnClick(chooseFiles).Bind(Control.IsEnabledProperty, model, nameof(model.CanEditFiles));

        View = Page(Stack(24,
            Target(),
            Stack(8, Heading("待发送文件"), FileSelection(chooseFiles)),
            history.Recent(showHistory)));
    }

    internal void SetNarrow(bool narrow) =>
        _deviceLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;

    private Border Target()
    {
        var signIn = Columns(16, [Auto, Star, Auto],
            Glyph("\uE77B", 22),
            Stack(3,
                new TextBlock { Text = "登录小米账号", TextWrapping = TextWrapping.Wrap },
                Detail("两台设备需登录同一小米账号，并连接同一局域网。")).Centered(),
            SignInButton);
        var picker = Stack(10,
            Columns(8, [Auto, Star, Auto], _deviceLabel, DevicePicker.Create(_model), RefreshButton),
            DevicePicker.Status(_model));
        return Card(new Grid
        {
            Children =
            {
                AccountView.SigningIn(_model),
                signIn.VisibleWhen(_model, nameof(_model.IsSignedOut)),
                picker.VisibleWhen(_model, nameof(_model.IsSignedIn))
            }
        });
    }

    private Grid FileSelection(RoutedEventHandler chooseFiles)
    {
        var hint = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 176,
            Style = Style("SubtleButtonStyle"),
            Content = Stack(14, Glyph("\uE898", 32), new TextBlock { Text = "将文件拖到这里" })
        }.OnClick(chooseFiles).Named("选择要发送的文件")
            .Themed(static button => button.Foreground = Brush("TextFillColorSecondaryBrush"))
            .VisibleWhen(_model, nameof(_model.ShowDropHint))
            .Bind(Control.IsEnabledProperty, _model, nameof(_model.CanEditFiles));
        var files = ItemList.Files(_model.Files, "待发送文件", 228)
            .VisibleWhen(_model, nameof(_model.HasFiles))
            .Bind(Control.IsEnabledProperty, _model, nameof(_model.CanEditFiles));
        files.Margin = new Thickness(16, 8, 16, 8);

        var panel = Card(Rows([Auto, Auto, Auto],
            new Grid { Children = { hint, files } },
            new ProgressBar().Named("正在读取文件信息")
                .Bind(ProgressBar.IsIndeterminateProperty, _model, nameof(_model.IsReadingFiles))
                .VisibleWhen(_model, nameof(_model.IsReadingFiles)),
            FileActions()));
        panel.Padding = new Thickness(0);
        return new Grid { Children = { panel, DropOutline } };
    }

    private Grid FileActions()
    {
        var actions = Columns(12, [Auto, Star, Auto],
            ChooseFilesButton,
            Detail().Centered().Bind(TextBlock.TextProperty, _model, nameof(_model.FileSummary))
                .VisibleWhen(_model, nameof(_model.HasFiles)),
            new Button
            {
                Content = Inline(8, Glyph("\uE724", 16), new TextBlock { Text = "发送" }),
                Style = Style("AccentButtonStyle"),
                Command = _model.SendCommand,
                MinWidth = 90
            }.VisibleWhen(_model, nameof(_model.IsSignedIn)));
        actions.Padding = new Thickness(16, 12, 16, 12);
        actions.BorderThickness = new Thickness(0, 1, 0, 0);
        return actions.Themed(static grid =>
        {
            grid.Background = Brush("CardBackgroundFillColorSecondaryBrush");
            grid.BorderBrush = Brush("DividerStrokeColorDefaultBrush");
        });
    }
}
