using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Views;
using Windows.UI.Core;
using static OhMyHyperConnect.Views.Ui;
using VirtualKey = Windows.System.VirtualKey;

namespace OhMyHyperConnect.Devices;

/// <summary>让 Windows 按画面内原生文本框的插入点定位候选窗。空闲时保留焦点，隐藏编辑框。</summary>
internal sealed class ScreenIme
{
    private readonly Func<ScreenInput, bool> _send;
    private readonly ScreenTextComposition _composition = new();
    private readonly TextBox _editor = new TextBox
    {
        PlaceholderText = "输入文字",
        MaxLength = ScreenInput.Text.MaxLength,
        MinWidth = 0,
        MinHeight = 0,
        Padding = new Thickness(5, 2, 5, 2),
        IsSpellCheckEnabled = false,
        IsTextPredictionEnabled = false,
        PreventKeyboardDisplayOnProgrammaticFocus = true,
        Opacity = 0
    }.Named("发送到手机的文字");
    private readonly Button _submit = new Button
    {
        Content = Glyph("\uE724", 16),
        Width = 32,
        Height = 32,
        Padding = new Thickness(0),
        AllowFocusOnInteraction = false,
        Visibility = Visibility.Collapsed
    }.Named("发送到手机").Tip("发送到手机");
    private readonly Grid _panel;
    private ScreenViewport? _frame;
    private (double X, double Y) _anchor = (0.5, 0.5);
    private bool _active;
    private bool _focused;
    private bool _manual;
    private int _revision;

    private bool AcceptsInput => _active && _focused;
    internal bool IsEditing => _manual || _composition.OwnsKeys;
    internal Canvas Layer { get; } = new();
    internal Border PointerShield { get; } = new() { Background = new SolidColorBrush(Colors.Transparent) };

    internal ScreenIme(Func<ScreenInput, bool> send)
    {
        _send = send;
        _panel = Columns(0, [Star, Auto], _editor, _submit);
        Layer.Children.Add(_panel);
        _submit.Click += (_, _) => Submit();
        _editor.TextChanged += (_, _) => _submit.IsEnabled = _editor.Text.Length != 0;
        _editor.GettingFocus += (_, _) => _focused = true;
        _editor.LosingFocus += (_, _) =>
        {
            _focused = false;
            Cancel();
        };
        _editor.PreviewKeyDown += KeyDown;
        // 文本框自动获得焦点时，本地粘贴快捷键不能把剪贴板内容送到手机。
        _editor.Paste += (_, args) => args.Handled = !_manual;
        _editor.BeforeTextChanging += (_, args) =>
        {
            if (args.NewText.Length == 0) return;
            if (!AcceptsInput || (!IsEditing && (Down(VirtualKey.Control) || HasSystemModifier))) args.Cancel = true;
        };
        _editor.TextCompositionStarted += (_, _) =>
        {
            if (!AcceptsInput) return;
            _composition.Begin();
            _editor.Opacity = 1;
        };
        _editor.TextChanging += (_, args) =>
        {
            if (!AcceptsInput || _manual || !args.IsContentChanging || _editor.Text.Length == 0) return;
            _composition.Changed();
            QueueCommit();
        };
        _editor.TextCompositionEnded += (_, _) =>
        {
            if (_manual)
            {
                _composition.Cancel();
                return;
            }
            _composition.End();
            QueueCommit();
        };
    }

    internal void SetActive(bool active)
    {
        _active = active;
        if (active) _focused = _editor.FocusState != FocusState.Unfocused;
        else Cancel();
    }

    internal void Focus(bool manual = false)
    {
        if (!_active || !_editor.Focus(FocusState.Programmatic)) return;
        _focused = true;
        if (!manual) return;
        _revision++;
        _manual = true;
        PointerShield.IsHitTestVisible = false;
        _submit.Visibility = Visibility.Visible;
        _submit.IsEnabled = _editor.Text.Length != 0;
        _editor.Opacity = 1;
        if (_frame is { } frame) Arrange(frame);
    }

    internal void SetAnchor(ScreenPoint point, int width, int height) =>
        _anchor = ((double)point.X / width, (double)point.Y / height);

    internal void ResetAnchor()
    {
        Cancel();
        _anchor = (0.5, 0.5);
    }

    internal void Arrange(ScreenViewport frame)
    {
        _frame = frame;
        var (x, y) = frame.Project(_anchor.X, _anchor.Y);
        // 右侧优先缩短输入框，尽量让插入点留在点击处。所有尺寸均为 DIP。
        var minimum = _manual ? 160 : 40;
        var left = Math.Clamp(x - 6, frame.Left, frame.Left + Math.Max(0, frame.Width - minimum));
        var height = Math.Min(32, frame.Height);
        _panel.Width = Math.Min(_manual ? 224 : 168, frame.Width - (left - frame.Left));
        _panel.Height = height;
        Canvas.SetLeft(_panel, left);
        Canvas.SetTop(_panel, Math.Clamp(y - height / 2, frame.Top, frame.Top + (frame.Height - height)));
    }

    internal void Cancel()
    {
        _revision++;
        _composition.Cancel();
        if (_manual)
        {
            _manual = false;
            PointerShield.IsHitTestVisible = true;
            _submit.Visibility = Visibility.Collapsed;
            if (_frame is { } frame) Arrange(frame);
        }
        _editor.Opacity = 0;
        if (_editor.Text.Length > 0) _editor.Text = string.Empty;
    }

    private void Submit()
    {
        if (_manual && AcceptsInput && !_composition.OwnsKeys && _editor.Text.Length > 0 &&
            _send(new ScreenInput.Text(_editor.Text))) Cancel();
    }

    private void QueueCommit()
    {
        if (!_composition.CanCommit) return;
        // 等本轮原生编辑完成再读取最终值，清空文本框产生的通知不参与提交。
        var revision = ++_revision;
        if (!_editor.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, () =>
        {
            if (revision == _revision) Commit();
        })) Cancel();
    }

    private void Commit()
    {
        if (!AcceptsInput || _manual || !_composition.CanCommit) return;
        var text = _composition.Take(_editor.Text);
        if (_composition.CanCommit) return; // 高代理项仍在等待配对。
        Cancel();
        if (text != null) _send(text);
    }

    private void KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || !AcceptsInput || HasSystemModifier) return;
        var control = Down(VirtualKey.Control);
        if (control && (IsEditing || args.Key == VirtualKey.Escape)) return;
        // 长按 Esc 退出全屏或取消输入时，后续重复按键不能再触发手机返回。
        if (args.Key == VirtualKey.Escape && args.KeyStatus.WasKeyDown)
        {
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.Escape && IsEditing)
        {
            Cancel();
            args.Handled = true;
            return;
        }
        if (_composition.OwnsKeys) return;
        if (_manual)
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                Submit();
            }
            return;
        }
        var shift = Down(VirtualKey.Shift);
        if (PhoneKey(args.Key, control, shift) is not { } code) return;
        args.Handled = true;
        Commit();
        if (_composition.CanCommit) return;
        var modifiers = ScreenKeyModifiers.None;
        if (shift) modifiers |= ScreenKeyModifiers.Shift;
        if (control) modifiers |= ScreenKeyModifiers.Control;
        _send(new ScreenInput.Key(code) { Modifiers = modifiers });
    }

    private static ScreenKey? PhoneKey(VirtualKey key, bool control, bool shift) =>
        key switch
        {
            VirtualKey.Escape when !shift => ScreenKey.Back,
            VirtualKey.Home when !control && !shift => ScreenKey.Home,
            VirtualKey.Home => ScreenKey.MoveHome,
            VirtualKey.End => ScreenKey.MoveEnd,
            VirtualKey.PageUp => ScreenKey.PageUp,
            VirtualKey.PageDown => ScreenKey.PageDown,
            VirtualKey.Insert when !control && !shift => ScreenKey.Insert,
            // Ctrl+上下由窗口处理为手机音量键。
            VirtualKey.Up when !control || shift => ScreenKey.Up,
            VirtualKey.Down when !control || shift => ScreenKey.Down,
            VirtualKey.Left => ScreenKey.Left,
            VirtualKey.Right => ScreenKey.Right,
            VirtualKey.Enter when !control => ScreenKey.Enter,
            VirtualKey.Back => ScreenKey.Backspace,
            VirtualKey.Delete => ScreenKey.Delete,
            VirtualKey.A when control && !shift => ScreenKey.A,
            // 复制、剪切和粘贴只向手机发送组合键，本机粘贴仍由手动编辑框处理。
            VirtualKey.C when control && !shift => ScreenKey.C,
            VirtualKey.X when control && !shift => ScreenKey.X,
            VirtualKey.V when control && !shift => ScreenKey.V,
            VirtualKey.Y when control && !shift => ScreenKey.Y,
            VirtualKey.Z when control => ScreenKey.Z,
            _ => null
        };

    internal static bool Down(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    internal static bool HasSystemModifier =>
        Down(VirtualKey.Menu) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows);
}
