using System.ComponentModel;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.ViewModels;
using Windows.System;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Views;

internal static partial class DeviceCard
{
    private static Button ClipboardTextButton(MainViewModel owner, DeviceViewModel? model)
    {
        var button = new Button { Content = "发送文本", IsEnabled = false }
            .Named("发送文本到手机剪贴板").Tip("剪贴板互通连接后可发送文本");
        if (model == null) return button;
        button.Bind(AutomationProperties.HelpTextProperty, model, nameof(model.DeviceName));
        var flyout = new Flyout();
        button.Flyout = flyout;
        button.Loaded += (_, _) =>
        {
            model.PropertyChanged += CheckConnection;
            owner.PropertyChanged += CheckConnection;
            Refresh();
        };
        button.Unloaded += (_, _) =>
        {
            model.PropertyChanged -= CheckConnection;
            owner.PropertyChanged -= CheckConnection;
            flyout.Hide();
            if (!model.IsCurrentDevice(owner)) model.CancelPendingClipboardText();
        };
        flyout.Opening += (_, _) =>
        {
            if (model.IsCurrentDevice(owner) && model.CanSendClipboardText)
                flyout.Content = ClipboardTextEditor(owner, model, button.XamlRoot, flyout);
        };
        flyout.Opened += (_, _) => Refresh();
        // 每次打开都新建输入框，关闭时连同撤销历史一起释放。已提交项仍归原设备会话。
        flyout.Closed += (_, _) => flyout.Content = null;
        return button;

        void CheckConnection(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(model.ClipboardReady) or nameof(model.ClipboardEnabled) or
                nameof(model.CanToggleClipboard) or nameof(owner.CurrentDevice) or nameof(owner.IsSignedIn) or
                nameof(owner.IsChangingAccount)) Refresh();
        }

        void Refresh()
        {
            var current = model.IsCurrentDevice(owner);
            button.IsEnabled = current && model.CanSendClipboardText;
            if (!button.IsEnabled) flyout.Hide();
            if (!current) model.CancelPendingClipboardText();
        }
    }

    private static FrameworkElement ClipboardTextEditor(MainViewModel owner, DeviceViewModel model,
        XamlRoot root, Flyout flyout)
    {
        var target = Heading("").Bind(TextBlock.TextProperty, model, nameof(model.DeviceName))
            .Bind(ToolTipService.ToolTipProperty, model, nameof(model.DeviceName));
        target.MaxLines = 2;
        target.TextTrimming = TextTrimming.CharacterEllipsis;
        var input = new TextBox
        {
            PlaceholderText = "输入要发送到手机剪贴板的文本",
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 88, MaxHeight = 180,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            // 多留一个码元，超长粘贴必须触发校验，不能把截断后的前缀当成合法全文。
            MaxLength = ITextClipboard.MaxTextBytes + 1
        }.Named("要发送的文本");
        var hint = Detail().Live();
        var send = new Button { Content = "发送", Style = Style("AccentButtonStyle") }.Tip("发送 (Ctrl+Enter)");
        var close = new Button { Content = "关闭" }.OnClick((_, _) => flyout.Hide());
        var items = ItemList.Cards<ClipboardSendViewModel>(6, model, nameof(model.ClipboardSends),
            () => model.ClipboardSends, ClipboardSendRow);
        var content = Page(Stack(8, target, input, hint, items));
        content.Padding = new Thickness(0, 0, 6, 0);
        content.MaxHeight = Math.Clamp(root.Size.Height - 170, 118, 400);
        var panel = Stack(12, content, Inline(8, send, close));
        panel.Width = Math.Clamp(root.Size.Width - 88, 190, 336);
        send.KeyboardAccelerators.Add(new KeyboardAccelerator
        {
            Key = VirtualKey.Enter, Modifiers = VirtualKeyModifiers.Control, ScopeOwner = panel
        });
        input.Loaded += (_, _) => input.Focus(FocusState.Programmatic);
        input.TextChanged += (_, _) => Validate();
        send.Click += (_, _) =>
        {
            if (!send.IsEnabled) return;
            if (model.QueueClipboardText(owner, input.Text) is { } error)
            {
                hint.Text = error;
                return;
            }
            input.Text = "";
            Validate();
            input.Focus(FocusState.Programmatic);
        };
        Validate();
        return panel;

        void Validate()
        {
            var text = input.Text;
            var error = ClipboardTextSend.ValidationError(text);
            send.IsEnabled = error == null && model.CanSendClipboardText && model.IsCurrentDevice(owner);
            hint.Text = text.Length == 0 ? "最多 60 KiB（UTF-8）" :
                error ?? $"{Encoding.UTF8.GetByteCount(text)} / {ITextClipboard.MaxTextBytes} 字节（UTF-8）";
        }
    }

    private static Grid ClipboardSendRow(ClipboardSendViewModel item)
    {
        var title = Detail($"第 {item.Number} 条").Centered();
        var status = Detail().Live().Bind(TextBlock.TextProperty, item, nameof(item.Status)).Centered();
        var cancel = new Button().Bind(ContentControl.ContentProperty, item, nameof(item.CancelLabel))
            .VisibleWhen(item, nameof(item.IsActive))
            .Tip("取消发送或停止后续取用，已发出的内容无法撤回")
            .OnClick((_, _) => item.Cancel());
        AutomationProperties.SetHelpText(cancel, title.Text);
        return Columns(8, [Auto, Star, Auto], title, status, cancel);
    }
}
