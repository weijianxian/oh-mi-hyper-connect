using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace OhMyHyperConnect.Shell;

internal sealed partial class DropPanelWindow
{
    private readonly DispatcherQueueTimer _dragTimer;
    private nint _capture;
    private long _releasedAt;
    private bool _receiving;

    private void CheckDrag(DispatcherQueueTimer sender, object args)
    {
        if (_closed || _receiving) return;
        try
        {
            var capture = FileDragCapture();
            if (capture != 0)
            {
                _releasedAt = 0;
                if (capture == _capture) return;
                ClearDrag();
                Dock();
                AppWindow.Show(false);
                _capture = capture;
                return;
            }

            if (_capture == 0)
            {
                if (_releasedAt != 0 && Environment.TickCount64 - _releasedAt >= 300) HideTarget();
                return;
            }
            _capture = 0;
            // OLE 可能先释放捕获，再把 Drop 投递给 WinUI。已进入目标时优先等 Drop 或 DragLeave。
            if (_hasFiles == true) _releasedAt = Environment.TickCount64;
            else HideTarget();
        }
        catch (Exception error) when (WindowPlacement.IsWindowError(error))
        {
            // 切换显示器时下次再按新的工作区定位。
            _capture = 0;
        }
    }

    private void HideTarget()
    {
        if (_closed) return;
        _releasedAt = 0;
        ClearDrag();
        if (AppWindow.IsVisible) AppWindow.Hide();
    }

    private void Dock()
    {
        var area = WindowPlacement.MoveToPointerDisplay(AppWindow);
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = WindowPlacement.CurrentDpi(handle) / 96d;
        var width = Math.Min(area.Width, (int)Math.Round(184 * scale));
        var height = Math.Min(area.Height, (int)Math.Round(56 * scale));
        AppWindow.MoveAndResize(new RectInt32(area.X + area.Width - width,
            area.Y + (area.Height - height) / 2, width, height));
    }

    // 只看前台文件视图和系统 OLE 捕获窗口。普通窗口移动、框选、地址栏选字均不属于文件拖动。
    // 真正的数据格式和复制权限在 WinUI 的拖放事件中核对，放下之前不读取选中项。
    private static nint FileDragCapture()
    {
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(0, ref info) || info.Capture == 0 || info.MoveSize != 0 || info.Focus == 0)
            return 0;
        if (ExplorerSelection.WindowClass(info.Capture) is not ("CLIPBRDWNDCLASS" or "OleMainThreadWndClass"))
            return 0;
        if (ExplorerSelection.WindowClass(info.Active) is not ("CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW"))
            return 0;
        var focus = ExplorerSelection.WindowClass(info.Focus);
        if (focus is "SysTreeView32" or "SHELLDLL_DefView") return info.Capture;
        return focus is "DirectUIHWND" or "SysListView32" &&
            ExplorerSelection.WindowClass(GetParent(info.Focus)) == "SHELLDLL_DefView" ? info.Capture : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public RectInt32 CaretBounds;
    }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint window);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in uint value, int size);
}
