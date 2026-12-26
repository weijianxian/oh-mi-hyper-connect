using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Views;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Dialogs;

/// <summary>相册详情内的照片查看区。缩放比例按屏幕物理像素计算，中心点使用转正后的照片像素。</summary>
internal sealed partial class CloudPhotoView
{
    private const double ZoomStep = 1.25;
    private const VirtualKey OemPlus = (VirtualKey)0xBB;
    private const VirtualKey OemMinus = (VirtualKey)0xBD;
    private readonly CancellationToken _closed;
    private readonly Image _image = new() { Stretch = Stretch.Fill, IsHitTestVisible = false, UseLayoutRounding = false };
    private readonly Canvas _surface = new()
    {
        Background = new SolidColorBrush(Colors.Transparent),
        ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.TranslateY | ManipulationModes.Scale,
        IsTabStop = true,
        UseSystemFocusVisuals = true,
        Visibility = Visibility.Collapsed
    };
    private readonly StackPanel _tools;
    private readonly TextBlock _info;
    private readonly string _metadata;
    private readonly TextBlock _percent = new() { MinWidth = 46, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _detailError = Detail("暂时无法显示原图细节，请缩小后重试。").Live();
    private XamlRoot? _root;
    private uint? _dragPointer;
    private Point _lastPoint;
    private double _dpi = 1;
    private double _zoom = 1;
    private double _centerX;
    private double _centerY;
    private bool _fit = true;

    internal FrameworkElement View { get; }
    internal Button Original { get; } = new() { Content = "查看原图", IsEnabled = false };

    internal CloudPhotoView(string name, TextBlock info, UIElement feedback, HyperlinkButton webLink,
        CancellationToken closed)
    {
        _closed = closed;
        _metadata = info.Text;
        _info = info.Centered().Live();
        _tools = Inline(4,
            Tool(Glyph("\uE71F", 16), "缩小", "−", () => Zoom(_zoom / ZoomStep)),
            _percent.Centered().Tip("滚轮缩放，拖动或按方向键平移"),
            Tool(Glyph("\uE8A3", 16), "放大", "+", () => Zoom(_zoom * ZoomStep)),
            Tool("适应窗口", "适应窗口", "0", Fit),
            Tool("1:1", "实际像素", "1", ActualSize));
        _tools.HorizontalAlignment = HorizontalAlignment.Center;
        _detailError.Visibility = _tools.Visibility = Visibility.Collapsed;
        View = new ScrollViewer
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsTabStop = false,
            Content = Stack(8, Columns(8, [Star, Auto], _info, Original), feedback, webLink,
                _surface, _tools, _detailError)
        };
        View.Loaded += (_, _) =>
        {
            if (_closed.IsCancellationRequested || _root != null) return;
            _root = View.XamlRoot;
            _root.Changed += RootChanged;
            Resize(_root);
        };
        View.Unloaded += (_, _) =>
        {
            Detach();
            if (_closed.IsCancellationRequested) Clear();
        };
        _surface.Named($"{name}，可用方向键平移");
        _surface.Children.Add(_image);
        _surface.SizeChanged += (_, args) =>
        {
            _surface.Clip = new RectangleGeometry { Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height) };
            ArrangeImage();
        };
        _surface.PointerWheelChanged += Wheel;
        _surface.PointerPressed += StartDrag;
        _surface.PointerMoved += Drag;
        _surface.PointerReleased += EndDrag;
        _surface.PointerCanceled += EndDrag;
        _surface.PointerCaptureLost += EndDrag;
        _surface.ManipulationDelta += (_, args) =>
        {
            if (args.PointerDeviceType == PointerDeviceType.Mouse) return;
            var delta = args.Delta;
            Zoom(_zoom * delta.Scale, args.Position, delta.Translation.X, delta.Translation.Y);
            args.Handled = true;
        };
    }

    private static Button Tool(object content, string name, string key, Action run) =>
        new Button { Content = content, Padding = new Thickness(8, 4, 8, 4) }
            .Named(name).Tip($"{name}（{key}）").OnClick((_, _) => run());

    private void Detach()
    {
        if (_root != null) _root.Changed -= RootChanged;
        _root = null;
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize(sender);

    private void Resize(XamlRoot root)
    {
        // 给标题、详情、命令区留出空间，并给裁切范围向外取整预留两个物理像素。
        var width = Math.Clamp(root.Size.Width - 128, 254, 1560);
        var height = Math.Clamp(root.Size.Height - 300, 120, 1060);
        View.Width = Math.Min(width, (MaxDetailWidth - 2) / root.RasterizationScale);
        View.MaxHeight = Math.Max(96, root.Size.Height - 208);
        _surface.Height = Math.Min(height, (MaxDetailHeight - 2) / root.RasterizationScale);
        if (_dpi == root.RasterizationScale) return;
        _dpi = root.RasterizationScale;
        ArrangeImage();
    }

    private void Fit()
    {
        _fit = true;
        ArrangeImage();
    }

    private void ActualSize()
    {
        _fit = false;
        Zoom(1);
    }

    private void Zoom(double requested, Point? anchor = null, double dx = 0, double dy = 0)
    {
        if (!CanDraw || !double.IsFinite(requested)) return;
        var next = Math.Clamp(requested, Math.Min(0.1, FitZoom), Math.Max(8, FitZoom));
        if (next != _zoom) _fit = false;
        // 保持指针或双指中心下的像素位置。键盘和工具栏默认以视口中心缩放。
        if (anchor is { } point)
        {
            _centerX += (point.X - _surface.ActualWidth / 2) * _dpi * (1 / _zoom - 1 / next);
            _centerY += (point.Y - _surface.ActualHeight / 2) * _dpi * (1 / _zoom - 1 / next);
        }
        _centerX -= dx * _dpi / _zoom;
        _centerY -= dy * _dpi / _zoom;
        _zoom = next;
        ArrangeImage();
    }

    private void Wheel(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_surface);
        var steps = point.Properties.MouseWheelDelta / 120d;
        if (point.Properties.IsHorizontalMouseWheel) Zoom(_zoom, dx: -steps * 48);
        else Zoom(_zoom * Math.Pow(ZoomStep, steps), point.Position);
        args.Handled = true;
    }

    private void StartDrag(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_surface);
        if (point.PointerDeviceType != PointerDeviceType.Mouse || !point.Properties.IsLeftButtonPressed ||
            !_surface.CapturePointer(args.Pointer)) return;
        _surface.Focus(FocusState.Pointer);
        _dragPointer = args.Pointer.PointerId;
        _lastPoint = point.Position;
        args.Handled = true;
    }

    private void Drag(object sender, PointerRoutedEventArgs args)
    {
        if (_dragPointer != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(_surface).Position;
        Zoom(_zoom, dx: point.X - _lastPoint.X, dy: point.Y - _lastPoint.Y);
        _lastPoint = point;
        args.Handled = true;
    }

    private void EndDrag(object sender, PointerRoutedEventArgs args)
    {
        if (_dragPointer != args.Pointer.PointerId) return;
        _dragPointer = null;
        _surface.ReleasePointerCapture(args.Pointer);
    }

    internal void HandleKey(object sender, KeyRoutedEventArgs args)
    {
        static bool Down(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

        if (args.Handled || _overview == null || _closed.IsCancellationRequested ||
            Down(VirtualKey.Menu) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) return;
        switch (args.Key)
        {
            case VirtualKey.Add or OemPlus: Zoom(_zoom * ZoomStep); break;
            case VirtualKey.Subtract or OemMinus: Zoom(_zoom / ZoomStep); break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0: Fit(); break;
            case VirtualKey.Number1 or VirtualKey.NumberPad1: ActualSize(); break;
            case VirtualKey.Left: Zoom(_zoom, dx: 48); break;
            case VirtualKey.Right: Zoom(_zoom, dx: -48); break;
            case VirtualKey.Up: Zoom(_zoom, dy: 48); break;
            case VirtualKey.Down: Zoom(_zoom, dy: -48); break;
            default: return;
        }
        args.Handled = true;
    }
}
