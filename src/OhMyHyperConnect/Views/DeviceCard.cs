using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using OhMyHyperConnect.Devices;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static class DeviceCard
{
    internal static Border Create(MainViewModel owner, DeviceViewModel? model, RoutedEventHandler chooseFiles)
    {
        var files = new Button { Tag = model, Content = "发送文件", IsEnabled = model != null };
        var screen = new Button { Content = "开始投屏", IsEnabled = model != null };
        var clipboard = new ToggleSwitch
        {
            MinWidth = 0, OffContent = "", OnContent = "", IsEnabled = model != null
        }.Named("剪贴板互通");
        if (model != null)
        {
            files.OnClick(chooseFiles).Bind(Control.IsEnabledProperty, model.Sender, nameof(model.Sender.CanEditFiles));
            screen.Bind(ContentControl.ContentProperty, model, nameof(model.ScreenAction))
                .Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
                .Bind(Control.IsEnabledProperty, model, nameof(model.CanToggleScreen))
                .OnClick((_, _) => ToggleScreen(model));
            clipboard.Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName))
                .Bind(Control.IsEnabledProperty, model, nameof(model.CanToggleClipboard))
                .Bind(ToggleSwitch.IsOnProperty, model, nameof(model.ClipboardEnabled), BindingMode.TwoWay);
        }
        else
        {
            clipboard.Bind(ToggleSwitch.IsOnProperty, owner, nameof(owner.RememberedClipboardEnabled));
        }

        var header = Row("\uE8AB", new TextBlock { Text = "文件互传" }, files);
        header.Padding = new Thickness(20, 16, 20, 16);

        var card = Card(Stack(0,
            header,
            Feature("\uE7F4", "投屏", model, nameof(model.ScreenStatus), screen),
            Feature("\uE77F", "剪贴板互通", model, nameof(model.ClipboardStatus), clipboard)));
        card.Padding = new Thickness(0);
        return card;
    }

    private static void ToggleScreen(DeviceViewModel model)
    {
        if (!model.CanToggleScreen) return;
        if (model.Screen == ScreenPhase.Idle) ScreenWindow.Open(model);
        else model.StopScreen();
    }

    private static Grid Row(string glyph, FrameworkElement label, Control action) =>
        Columns(16, [new GridLength(28), Star, Auto],
            Glyph(glyph, 20), label.Centered(), action.Centered());

    private static Border Feature(string glyph, string title, DeviceViewModel? model, string status, Control action) =>
        new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(20, 12, 20, 12),
            Child = Row(glyph, Stack(2,
                new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap },
                model == null ? new TextBlock { Visibility = Visibility.Collapsed }
                    : Detail().Live().Bind(TextBlock.TextProperty, model, status)), action)
        }.Themed(static row => row.BorderBrush = Brush("DividerStrokeColorDefaultBrush"));
}
