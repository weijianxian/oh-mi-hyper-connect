using System.Runtime.InteropServices;

namespace OhMyHyperConnect.Shell;

internal enum TrayCommand : uint
{
    Open = 1, Devices, Transfer, ReceiveFolder, Cloud, Settings, Exit, Unavailable, StopLocalRing, SendFiles,
    OpenDropPanel, CloseDropPanel, PauseLan, ResumeLan
}

internal readonly record struct TrayMenuState(bool IsRinging, bool? DropPanelOpen, bool? LanPaused);

/// <summary>复用主窗口的消息循环。仅在用户开启后台运行时占用通知区域。</summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 0x14A;
    private const uint Select = 0x400, KeySelect = 0x401, ContextMenu = 0x7B;
    private const uint Add = 0, Delete = 2, SetFocus = 3, SetVersion = 4;
    private const uint MessageFlag = 1, IconFlag = 2, TipFlag = 4, ShowTipFlag = 0x80;
    private const uint ImageIcon = 1, LoadFromFile = 0x10;
    private const uint MenuRightButton = 2, MenuReturnCommand = 0x100, MenuSeparator = 0x800;
    private const nuint SubclassId = 0x14A;

    private readonly SubclassProc _windowProc;
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly Action<TrayCommand> _dispatch;
    private readonly Func<TrayMenuState> _readState;
    private IconData _data;
    private bool _hooked;

    private TrayIcon(nint window, Action<TrayCommand> dispatch, Func<TrayMenuState> readState)
    {
        _dispatch = dispatch;
        _readState = readState;
        _windowProc = WindowProc;
        _data = new IconData
        {
            Size = (uint)Marshal.SizeOf<IconData>(),
            Window = window, Id = 1, Callback = CallbackMessage,
            Flags = MessageFlag | IconFlag | TipFlag | ShowTipFlag,
            Tip = "Oh My Hyper Connect", Version = 4
        };
    }

    internal static TrayIcon? Create(nint window, Action<TrayCommand> dispatch, Func<TrayMenuState> readState)
    {
        var icon = new TrayIcon(window, dispatch, readState);
        if (icon.Attach()) return icon;
        icon.Dispose();
        return null;
    }

    private bool Attach()
    {
        if (_taskbarCreated == 0) return false;
        var file = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        _data.Icon = LoadImage(0, file, ImageIcon, GetSystemMetrics(49), GetSystemMetrics(50), LoadFromFile);
        if (_data.Icon == 0) return false;
        _hooked = SetWindowSubclass(_data.Window, _windowProc, SubclassId, 0);
        return _hooked && Register();
    }

    private bool Register() =>
        Shell_NotifyIcon(Add, ref _data) && Shell_NotifyIcon(SetVersion, ref _data);

    private nint WindowProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data)
    {
        if (message == _taskbarCreated)
        {
            // Explorer 重启后旧图标已消失，恢复失败时让主窗口重新可见。
            if (!Register()) _dispatch(TrayCommand.Unavailable);
        }
        if (message != CallbackMessage || (ushort)(lParam >> 16) != _data.Id)
            return DefSubclassProc(window, message, wParam, lParam);

        switch ((uint)lParam & 0xffff)
        {
            case Select:
            case KeySelect:
                _dispatch(TrayCommand.Open);
                break;
            case ContextMenu:
                ShowMenu((short)wParam, (short)(wParam >> 16));
                break;
        }
        return 0;
    }

    private void ShowMenu(int x, int y)
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            var state = _readState();
            AppendMenu(menu, 0, (nuint)TrayCommand.Open, "打开主窗口");
            if (state.IsRinging) AppendMenu(menu, 0, (nuint)TrayCommand.StopLocalRing, Views.LocalRingView.StopLabel);
            AppendMenu(menu, 0, (nuint)TrayCommand.Devices, "我的设备");
            AppendMenu(menu, 0, (nuint)TrayCommand.Transfer, "文件互传");
            if (state.LanPaused != true) AppendMenu(menu, 0, (nuint)TrayCommand.SendFiles, "发送文件…");
            if (state.DropPanelOpen is bool open)
                AppendMenu(menu, 0, (nuint)(open ? TrayCommand.CloseDropPanel : TrayCommand.OpenDropPanel),
                    open ? "停用拖动文件时的浮窗" : "拖动文件时显示发送浮窗");
            AppendMenu(menu, 0, (nuint)TrayCommand.ReceiveFolder, "打开接收文件夹");
            if (state.LanPaused is bool paused)
                AppendMenu(menu, 0, (nuint)(paused ? TrayCommand.ResumeLan : TrayCommand.PauseLan),
                    paused ? "恢复局域网互联" : "暂停局域网互联…");
            AppendMenu(menu, 0, (nuint)TrayCommand.Cloud, "小米云盘");
            AppendMenu(menu, 0, (nuint)TrayCommand.Settings, "设置");
            AppendMenu(menu, MenuSeparator, 0, null);
            AppendMenu(menu, 0, (nuint)TrayCommand.Exit, "退出");
            var window = _data.Window;
            SetForegroundWindow(window);
            var command = TrackPopupMenu(menu, MenuRightButton | MenuReturnCommand, x, y, 0, window, 0);
            PostMessage(window, 0, 0, 0);
            if (!_hooked) return;
            if (command != 0) _dispatch((TrayCommand)command);
            else Shell_NotifyIcon(SetFocus, ref _data);
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (_hooked)
        {
            _hooked = false;
            Shell_NotifyIcon(Delete, ref _data);
            RemoveWindowSubclass(_data.Window, _windowProc, SubclassId);
        }
        if (_data.Icon == 0) return;
        DestroyIcon(_data.Icon);
        _data.Icon = 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint command, ref IconData data);
    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint window, SubclassProc callback, nuint id, nint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint item, string? text);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint menu);
}
