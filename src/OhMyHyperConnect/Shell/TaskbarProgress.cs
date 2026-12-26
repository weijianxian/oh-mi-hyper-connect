using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace OhMyHyperConnect.Shell;

/// <summary>在主窗口的 UI 线程合并进度更新。空快照清除进度，总量为零时显示不确定进度。</summary>
internal sealed class TaskbarProgress : IDisposable
{
    private const nuint SubclassId = 0x14B;
    private const uint ShowWindowMessage = 0x0018;
    private const uint DestroyMessage = 0x0082; // WM_NCDESTROY
    private const ulong Scale = 1000;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);
    private readonly uint _buttonCreated = RegisterWindowMessage("TaskbarButtonCreated");
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly nint _window;
    private readonly SubclassProc _windowProc;
    private readonly DispatcherQueueTimer _timer;
    private readonly Func<(decimal Completed, decimal Total)?> _read;
    private TaskbarList? _taskbar;
    private Indicator _applied;
    private bool _buttonReady;
    private bool _recreate;
    private bool _disposed;

    private enum State : uint { None = 0, Indeterminate = 1, Normal = 2 }
    private readonly record struct Indicator(State State, ulong Units);

    private TaskbarProgress(nint window, DispatcherQueue dispatcher, Func<(decimal Completed, decimal Total)?> read)
    {
        _window = window;
        _windowProc = WindowProc;
        _read = read;
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Interval = RefreshInterval;
    }

    internal static TaskbarProgress? Create(nint window, DispatcherQueue dispatcher,
        Func<(decimal Completed, decimal Total)?> read)
    {
        var progress = new TaskbarProgress(window, dispatcher, read);
        if (progress._buttonCreated == 0) return null;
        progress._timer.Tick += progress.OnTick;
        if (SetWindowSubclass(window, progress._windowProc, SubclassId, 0)) return progress;
        progress._timer.Tick -= progress.OnTick;
        return null;
    }

    private nint WindowProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data)
    {
        try
        {
            if (message == DestroyMessage)
            {
                _buttonReady = false;
                Dispose();
            }
            else if (message == ShowWindowMessage && wParam == 0) _buttonReady = false;
            else if (!_disposed && (message == _buttonCreated || (_taskbarCreated != 0 && message == _taskbarCreated)))
            {
                // Explorer 重启或从托盘恢复时，等按钮就绪再在消息回调外重建接口。
                // TaskbarCreated 也可能只是 DPI 变化，不能单独用它判断按钮已就绪。
                _buttonReady |= message == _buttonCreated;
                _recreate = true;
                _timer.Interval = RefreshInterval;
                RequestUpdate();
            }
        }
        catch (Exception) { /* 窗口销毁期间调度队列可能已关闭。 */ }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    internal void RequestUpdate()
    {
        if (!_disposed && _buttonReady && !_timer.IsRunning) _timer.Start();
    }

    private void OnTick(DispatcherQueueTimer sender, object? args)
    {
        if (_disposed || !_buttonReady) return;
        if (_recreate)
        {
            _recreate = false;
            ReleaseTaskbar();
        }
        if (_read() is not { } progress)
        {
            Clear();
            return;
        }

        var indicator = progress.Total > 0
            ? new Indicator(State.Normal, (ulong)(progress.Completed / progress.Total * Scale))
            : new Indicator(State.Indeterminate, 0);
        if (_taskbar != null && indicator == _applied) return;
        if (TryApply(indicator))
        {
            _applied = indicator;
            _timer.Interval = RefreshInterval;
            return;
        }

        // 失败后丢弃旧接口，静止的进度只补试一次。后续更新也沿用退避间隔，直到成功。
        ReleaseTaskbar();
        if (_timer.Interval == RetryInterval) return;
        _timer.Interval = RetryInterval;
        _timer.Start();
    }

    internal void Clear()
    {
        _timer.Stop();
        _timer.Interval = RefreshInterval;
        if (_buttonReady && _applied.State != State.None && !TryApply(default))
        {
            ReleaseTaskbar();
            TryApply(default);
        }
        _applied = default;
        ReleaseTaskbar();
    }

    private bool TryApply(Indicator indicator)
    {
        try
        {
            if (_taskbar == null)
            {
                _taskbar = new TaskbarList();
                if (((ITaskbarList3)_taskbar).HrInit() != 0) return false;
            }
            var list = (ITaskbarList3)_taskbar;
            // SetProgressValue 会从不确定状态直接切回正常进度。
            return indicator.State == State.Normal
                ? list.SetProgressValue(_window, indicator.Units, Scale) == 0
                : list.SetProgressState(_window, indicator.State) == 0;
        }
        catch (Exception)
        {
            // Shell 不可用或连接已断开时，互传和窗口关闭仍可继续。
            return false;
        }
    }

    private void ReleaseTaskbar()
    {
        if (_taskbar is not { } taskbar) return;
        _taskbar = null;
        try { Marshal.ReleaseComObject(taskbar); }
        catch (InvalidComObjectException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveWindowSubclass(_window, _windowProc, SubclassId);
        try
        {
            _timer.Tick -= OnTick;
            Clear();
        }
        finally { ReleaseTaskbar(); }
    }

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    private class TaskbarList { }

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        // 按 Windows SDK 的顺序保留 ITaskbarList 和 ITaskbarList2 的全部方法槽位。
        [PreserveSig] int HrInit();
        void AddTab(nint window);
        void DeleteTab(nint window);
        void ActivateTab(nint window);
        void SetActiveAlt(nint window);
        void MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        [PreserveSig] int SetProgressValue(nint window, ulong completed, ulong total);
        [PreserveSig] int SetProgressState(nint window, State state);
    }

    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint window, SubclassProc callback, nuint id, nint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
