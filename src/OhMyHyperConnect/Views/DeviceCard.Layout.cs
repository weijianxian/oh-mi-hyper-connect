using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.ViewModels;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static partial class DeviceCard
{
    // 只移动网格中的行列，保留当前焦点、弹层和设备绑定。
    private static Grid Pair(Border first, Border second)
    {
        var pair = Columns(4, [Star, Star], first, second);
        pair.RowDefinitions.Add(new RowDefinition { Height = Auto });
        pair.RowDefinitions.Add(new RowDefinition { Height = Auto });
        pair.SizeChanged += (_, args) =>
        {
            bool narrow = args.NewSize.Width < 720;
            Grid.SetColumnSpan(first, narrow ? 2 : 1);
            Grid.SetColumnSpan(second, narrow ? 2 : 1);
            Grid.SetColumn(second, narrow ? 0 : 1);
            Grid.SetRow(second, narrow ? 1 : 0);
            pair.RowSpacing = narrow ? 4 : 0;
        };
        return pair;
    }

    private static Border Feature(string glyph, string title, DeviceViewModel? model, string? status,
        FrameworkElement action, FrameworkElement? options = null)
    {
        var icon = Glyph(glyph, 20).Centered();
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var label = Stack(2, new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap }).Centered();
        if (model != null && status != null)
            label.Children.Add(Detail().Live().Bind(TextBlock.TextProperty, model, status));

        var row = options == null
            ? Columns(12, [new GridLength(24), Star, Auto], icon, label, action.Centered())
            : Columns(12, [new GridLength(24), Star, Auto, Auto], icon, label, options.Centered(), action.Centered());
        row.RowDefinitions.Add(new RowDefinition { Height = Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = Auto });
        if (options == null) ArrangeAction(row, label, action);
        else ArrangeOptions(row, label, options);

        var card = Card(row.Centered());
        card.Padding = new Thickness(16, 12, 16, 12);
        card.MinHeight = 64;
        return card;
    }

    private static void ArrangeAction(Grid row, StackPanel label, FrameworkElement action)
    {
        action.HorizontalAlignment = HorizontalAlignment.Right;
        row.SizeChanged += Arrange;
        action.SizeChanged += Arrange;

        void Arrange(object sender, SizeChangedEventArgs args)
        {
            // 按操作区实宽给标题和状态留位，兼顾文本缩放和动态操作名。
            bool narrow = row.ActualWidth < action.ActualWidth + 184;
            Grid.SetColumnSpan(label, narrow ? 2 : 1);
            Grid.SetRow(action, narrow ? 1 : 0);
            Grid.SetColumn(action, narrow ? 1 : 2);
            Grid.SetColumnSpan(action, narrow ? 2 : 1);
            action.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            row.RowSpacing = narrow ? 8 : 0;
        }
    }

    private static void ArrangeOptions(Grid row, StackPanel label, FrameworkElement options)
    {
        options.HorizontalAlignment = HorizontalAlignment.Left;
        row.SizeChanged += Arrange;
        options.SizeChanged += Arrange;

        void Arrange(object sender, SizeChangedEventArgs args)
        {
            // 开关始终靠右，选择应用、同步内容和停止本机响铃可以移到说明下方。
            bool narrow = row.ActualWidth < options.ActualWidth + 352;
            Grid.SetColumnSpan(label, narrow ? 2 : 1);
            Grid.SetRow(options, narrow ? 1 : 0);
            Grid.SetColumn(options, narrow ? 1 : 2);
            Grid.SetColumnSpan(options, narrow ? 3 : 1);
            options.Margin = narrow ? new Thickness(0, 6, 0, 0) : new Thickness(0);
        }
    }

    private static Button DescribeAction(string title, Button button)
    {
        // 投屏与相机都可能显示“取消”或“重试”，读屏时同时说明操作对象。
        long token = 0;
        button.Loaded += (_, _) =>
        {
            UpdateName();
            token = button.RegisterPropertyChangedCallback(ContentControl.ContentProperty, (_, _) => UpdateName());
        };
        button.Unloaded += (_, _) => button.UnregisterPropertyChangedCallback(ContentControl.ContentProperty, token);
        return button;

        void UpdateName() => button.Named($"{title}，{button.Content}");
    }
}
