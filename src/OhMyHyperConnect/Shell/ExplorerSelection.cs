using System.Runtime.InteropServices;
using System.Text;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Shell;

/// <summary>在独立 STA 上读取前台资源管理器可见标签页的选择。所有 COM 引用均留在该线程。</summary>
internal static class ExplorerSelection
{
    private static readonly Guid TopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    internal static bool IsExplorer(nint window) => WindowClass(window) is "CabinetWClass" or "ExploreWClass";

    internal static string WindowClass(nint window)
    {
        var name = new StringBuilder(64);
        return GetClassName(window, name, name.Capacity) > 0 ? name.ToString() : "";
    }

    internal static Task<string[]> ReadAsync(nint foreground, CancellationToken token)
    {
        var result = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var paths = Read(foreground, token);
                token.ThrowIfCancellationRequested();
                result.TrySetResult(paths);
            }
            catch (Exception) when (token.IsCancellationRequested) { result.TrySetCanceled(token); }
            catch (Exception error) { result.TrySetException(error); }
        }) { IsBackground = true, Name = "Explorer selection" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static string[] Read(nint foreground, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        object windows = new ShellWindows();
        try
        {
            int count = ((dynamic)windows).Count;
            string[]? selection = null;
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (foreground != GetForegroundWindow()) return [];
                object? window = null;
                try
                {
                    window = ((dynamic)windows).Item(i);
                    if (window is not IServiceProvider services ||
                        (nint)Convert.ToInt64(((dynamic)window).HWND) != foreground) continue;

                    // Win11 的多个标签页可能共用顶层 HWND。只接受可见且隶属该前台窗口的文件视图。
                    var view = GetViewWindow(services);
                    if (!IsChild(foreground, view) || !IsWindowVisible(view)) continue;
                    if (selection != null) throw new FileSelectionException("无法确认当前标签页，请使用“发送到”菜单。");
                    selection = ReadItems(window, token);
                    if (!IsWindowVisible(view) || GetViewWindow(services) != view) return [];
                }
                catch (COMException) when (window == null)
                {
                    // 窗口在枚举期间关闭。
                }
                finally { Release(window); }
            }
            return selection ?? [];
        }
        finally { Release(windows); }
    }

    private static nint GetViewWindow(IServiceProvider services)
    {
        var browserId = typeof(IShellBrowser).GUID;
        services.QueryService(TopLevelBrowser, browserId, out var browser);
        try
        {
            browser.QueryActiveShellView(out var view);
            try
            {
                view.GetWindow(out var handle);
                return handle;
            }
            finally { Release(view); }
        }
        finally { Release(browser); }
    }

    private static string[] ReadItems(object window, CancellationToken token)
    {
        object document = ((dynamic)window).Document;
        object? items = null;
        try
        {
            items = ((dynamic)document).SelectedItems();
            int count = ((dynamic)items).Count;
            if (count > DesktopLaunch.MaxPaths) throw new FileSelectionException(DesktopLaunch.TooManyPaths);
            var paths = new string[count];
            var characters = 0;
            for (var i = 0; i < count; ++i)
            {
                token.ThrowIfCancellationRequested();
                object item = ((dynamic)items).Item(i);
                try
                {
                    if (!(bool)((dynamic)item).IsFileSystem || ((dynamic)item).Path is not string path ||
                        !Path.IsPathFullyQualified(path))
                        throw new FileSelectionException("请选择可在本机访问的文件或文件夹。");
                    characters += path.Length;
                    if (characters > DesktopLaunch.MaxPathCharacters)
                        throw new FileSelectionException(DesktopLaunch.TooManyPaths);
                    paths[i] = path;
                }
                finally { Release(item); }
            }
            return paths;
        }
        finally
        {
            Release(items);
            Release(document);
        }
    }

    private static void Release(object? instance)
    {
        if (instance != null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
    }

    [ComImport, Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")]
    private sealed class ShellWindows { }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        void QueryService(in Guid service, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellBrowser result);
    }

    // 前两项来自 IOleWindow，保留直至 QueryActiveShellView 的原生槽位顺序。
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow(out nint window);
        void ContextSensitiveHelp(int enter);
        void InsertMenusSB(nint menu, nint widths);
        void SetMenuSB(nint menu, nint reserved, nint active);
        void RemoveMenusSB(nint menu);
        void SetStatusTextSB(nint text);
        void EnableModelessSB(int enable);
        void TranslateAcceleratorSB(nint message, ushort id);
        void BrowseObject(nint item, uint flags);
        void GetViewStateStream(uint mode, out nint stream);
        void GetControlWindow(uint id, out nint window);
        void SendControlMsg(uint id, uint message, nuint wParam, nint lParam, out nint result);
        void QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView view);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        void GetWindow(out nint window);
    }

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int capacity);
    [DllImport("user32.dll")]
    private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
}
