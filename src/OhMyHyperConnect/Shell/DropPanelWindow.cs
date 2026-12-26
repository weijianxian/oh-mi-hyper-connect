using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Shell;

/// <summary>本次登录的临时投放目标。拖放结束只隐藏窗口，关闭开关才停止监听。</summary>
internal sealed partial class DropPanelWindow : Window
{
    private readonly Func<bool> _canDrop;
    private readonly Func<DragEventArgs, Task> _select;
    private readonly TextBlock _label = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis }.Live();
    private readonly Border _highlight = new() { IsHitTestVisible = false, Opacity = 0 };
    private string _status = "拖入文件";
    private bool? _hasFiles;
    private bool _closed;

    internal DropPanelWindow(Func<bool> canDrop, Func<DragEventArgs, Task> select)
    {
        _canDrop = canDrop;
        _select = select;
        _dragTimer = DispatcherQueue.CreateTimer();
        _dragTimer.Interval = TimeSpan.FromMilliseconds(80);
        _dragTimer.Tick += CheckDrag;
        Closed += OnClosed;
    }

    internal bool IsOpen => !_closed && AppWindow.IsVisible;

    internal void Start()
    {
        Title = "拖放发送 · Oh My Hyper Connect";
        // 工具窗口即使关闭标题栏也会保留 WS_DLGFRAME，深色模式下四周仍有浅色边缘。
        var presenter = OverlappedPresenter.CreateForContextMenu();
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsResizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            const int borderColor = 34;
            const uint colorNone = 0xFFFFFFFE;
            _ = DwmSetWindowAttribute(WinRT.Interop.WindowNative.GetWindowHandle(this), borderColor, colorNone, sizeof(uint));
        }

        var row = Inline(10, Glyph("\uE898", 18), _label.Centered());
        row.HorizontalAlignment = HorizontalAlignment.Center;
        row.IsHitTestVisible = false;
        var root = new Grid
        {
            AllowDrop = true,
            Children =
            {
                _highlight.Themed(static border => border.Background = Brush("AccentFillColorDefaultBrush")),
                row
            }
        }.Themed(static grid => grid.Background = Brush("SolidBackgroundFillColorBaseBrush"));
        root.DragEnter += DragOver;
        root.DragOver += DragOver;
        root.DragLeave += (_, _) =>
        {
            ClearDrag();
            if (_releasedAt != 0 && !_receiving) HideTarget();
        };
        root.Drop += Drop;
        Content = root;
        _dragTimer.Start();
    }

    internal void Update(string? unavailable)
    {
        if (_closed) return;
        _status = unavailable ?? "拖入文件";
        if (unavailable != null || _hasFiles != true) ClearDrag();
    }

    private void ClearDrag()
    {
        _hasFiles = null;
        _highlight.Opacity = 0;
        _label.Text = _status;
    }

    private bool CanAccept(DragEventArgs args)
    {
        try
        {
            _hasFiles ??= args.DataView.Contains(StandardDataFormats.StorageItems);
            return _hasFiles.Value && (args.AllowedOperations & DataPackageOperation.Copy) != 0 &&
                IsOpen && _canDrop();
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            // 拖放源可能在拖动中途退出或撤销数据。
            return false;
        }
    }

    private void DragOver(object sender, DragEventArgs args)
    {
        args.Handled = true;
        var accept = CanAccept(args);
        args.AcceptedOperation = accept ? DataPackageOperation.Copy : DataPackageOperation.None;
        _highlight.Opacity = accept ? 0.18 : 0;
        _label.Text = accept ? "松开选择设备" : _status;
        if (accept && args.DragUIOverride is { } preview) preview.Caption = "预览并选择接收设备";
    }

    private async void Drop(object sender, DragEventArgs args)
    {
        args.Handled = true;
        args.AcceptedOperation = DataPackageOperation.None;
        _hasFiles = null;
        if (!CanAccept(args))
        {
            HideTarget();
            return;
        }
        _receiving = true;
        try { await _select(args); }
        finally
        {
            _receiving = false;
            HideTarget();
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _dragTimer.Stop();
        _dragTimer.Tick -= CheckDrag;
    }
}
