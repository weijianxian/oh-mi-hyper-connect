using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Views;
using Windows.Foundation;
using Windows.System;

namespace OhMyHyperConnect.Devices;

/// <summary>每个投屏窗口独立接收输入。只有画面获得焦点时才转发键盘事件。</summary>
internal sealed partial class ScreenControls
{
    internal const int Height = 48;
    private readonly Func<ScreenInput, bool> _send;
    private readonly Action<double> _setVolume;
    private readonly ScreenIme _ime;
    private readonly ScreenWheel _wheel = new();
    private (uint Id, ScreenPointerButton Button)? _pointer;
    private bool _rightClickBack = true;
    private Point? _tapStart;
    private ScreenPoint _last;
    private int _width;
    private int _height;
    private long _lastMove;

    internal Grid Surface { get; }
    internal CommandBar Toolbar { get; }

    internal bool RightClickBack
    {
        get => _rightClickBack;
        set
        {
            if (_rightClickBack == value) return;
            if (_pointer?.Button == ScreenPointerButton.Right) ReleasePointer();
            _rightClickBack = value;
        }
    }

    internal ScreenControls(Func<ScreenInput, bool> send, Action<double> setVolume)
    {
        _send = send;
        _setVolume = setVolume;
        _ime = new ScreenIme(send);
        // 自动输入时让透明层接管指针。手动编辑时仅输入框和发送按钮接管自己的区域。
        Surface = new Grid
        {
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Colors.Transparent),
            Children = { _ime.Layer, _ime.PointerShield }
        }.Named("手机画面");
        Surface.PointerPressed += Pressed;
        Surface.PointerMoved += Moved;
        Surface.PointerReleased += Released;
        Surface.PointerCanceled += CaptureEnded;
        Surface.PointerCaptureLost += CaptureEnded;
        Surface.PointerWheelChanged += Scrolled;
        Surface.SizeChanged += (_, _) =>
        {
            ResetPointerInput();
            LayoutEditor();
        };
        Surface.LosingFocus += (_, _) => ResetPointerInput();
        Surface.Unloaded += (_, _) => ResetPointerInput();

        Toolbar = CreateToolbar();
    }

    internal void Show(int width, int height)
    {
        var firstFrame = Surface.Visibility != Visibility.Visible;
        if (width != _width || height != _height)
        {
            ResetPointerInput();
            if ((_width > _height) != (width > height)) _ime.ResetAnchor();
        }
        _width = width;
        _height = height;
        UpdateCaptureButton();
        Surface.Visibility = Toolbar.Visibility = Visibility.Visible;
        LayoutEditor();
        if (firstFrame) _ime.Focus();
    }

    internal void SetActive(bool active)
    {
        _ime.SetActive(active);
        if (!active) ResetPointerInput();
    }

    private void LayoutEditor()
    {
        if (ScreenViewport.Fit(Surface.ActualWidth, Surface.ActualHeight, _width, _height) is { } frame)
            _ime.Arrange(frame);
    }

    private ScreenPoint? Position(Point point, bool captured) =>
        ScreenPoint.Map(point.X, point.Y, Surface.ActualWidth, Surface.ActualHeight, _width, _height, captured);

    private bool SendPointer(ScreenPointerAction action, ScreenPoint position,
        ScreenPointerButton button = ScreenPointerButton.Left) =>
        _send(new ScreenInput.Pointer(action, position, _width > _height) { Button = button });

    private bool IsVideoTarget(PointerRoutedEventArgs args) =>
        args.OriginalSource is UIElement target && (target == Surface || target == _ime.PointerShield);

    private void Pressed(object sender, PointerRoutedEventArgs args)
    {
        if (_pointer != null || !IsVideoTarget(args)) return;
        var point = args.GetCurrentPoint(Surface);
        if (Position(point.Position, false) is not { } position) return;
        var right = point.Properties.IsRightButtonPressed;
        if (!right && !point.Properties.IsLeftButtonPressed) return;
        _ime.Cancel();
        _wheel.Reset();
        if (right) _ime.Focus();
        if (right && RightClickBack)
        {
            args.Handled = _send(new ScreenInput.Key(ScreenKey.Back));
            return;
        }
        if (!Surface.CapturePointer(args.Pointer)) return;
        var button = right ? ScreenPointerButton.Right : ScreenPointerButton.Left;
        if (!SendPointer(ScreenPointerAction.Press, position, button))
        {
            Surface.ReleasePointerCapture(args.Pointer);
            return;
        }
        _pointer = (args.Pointer.PointerId, button);
        _tapStart = right ? null : point.Position;
        _last = position;
        _lastMove = 0;
        args.Handled = true;
    }

    private void Moved(object sender, PointerRoutedEventArgs args)
    {
        if (_pointer is not { } pointer || pointer.Id != args.Pointer.PointerId) return;
        args.Handled = true;
        var point = args.GetCurrentPoint(Surface);
        // 同时按住两个鼠标键时，原按钮松开可能先收到移动事件。
        var held = pointer.Button == ScreenPointerButton.Right
            ? point.Properties.IsRightButtonPressed
            : point.Properties.IsLeftButtonPressed;
        if (point.PointerDeviceType == PointerDeviceType.Mouse && !held)
        {
            _last = Position(point.Position, true) ?? _last;
            ReleasePointer();
            return;
        }
        CheckTap(point.Position);
        if (Position(point.Position, true) is not { } position || position == _last) return;
        _last = position;
        var now = Environment.TickCount64;
        if (now - _lastMove < 8) return;
        _lastMove = now;
        SendPointer(ScreenPointerAction.Drag, position, pointer.Button);
    }

    private void Released(object sender, PointerRoutedEventArgs args)
    {
        if (_pointer?.Id != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(Surface).Position;
        CheckTap(point);
        var tap = _tapStart.HasValue ? Position(point, false) : null;
        _last = tap ?? Position(point, true) ?? _last;
        if (ReleasePointer() && tap is { } position)
        {
            _ime.SetAnchor(position, _width, _height);
            LayoutEditor();
            _ime.Focus();
        }
        args.Handled = true;
    }

    private void CheckTap(Point point)
    {
        // 在移动限频之前判断，一旦拖出容差，即使移回起点也不再算点击。
        if (_tapStart is not { } start) return;
        if (Math.Abs(point.X - start.X) > 4 || Math.Abs(point.Y - start.Y) > 4) _tapStart = null;
    }

    private void CaptureEnded(object sender, PointerRoutedEventArgs args)
    {
        if (_pointer?.Id == args.Pointer.PointerId) ReleasePointer();
    }

    private void ResetPointerInput()
    {
        ReleasePointer();
        _wheel.Reset();
    }

    private bool ReleasePointer()
    {
        if (_pointer is not { } pointer) return false;
        _pointer = null;
        _tapStart = null;
        var sent = SendPointer(ScreenPointerAction.Release, _last, pointer.Button);
        Surface.ReleasePointerCaptures();
        return sent;
    }

    private void Scrolled(object sender, PointerRoutedEventArgs args)
    {
        var modifiers = args.KeyModifiers;
        if (_pointer != null || !IsVideoTarget(args) || (modifiers & ~VirtualKeyModifiers.Shift) != 0) return;
        var point = args.GetCurrentPoint(Surface);
        if (Position(point.Position, false) is not { } position) return;
        var properties = point.Properties;
        var delta = properties.MouseWheelDelta;
        if (delta == 0) return;
        var (action, steps) = _wheel.Accumulate(delta, properties.IsHorizontalMouseWheel,
            (modifiers & VirtualKeyModifiers.Shift) != 0);
        args.Handled = true;
        for (var step = 0; step < steps; step++)
        {
            if (!SendPointer(action, position)) break;
        }
    }
}
