using Microsoft.UI.Dispatching;
using OhMyHyperConnect.Shell;
using OhMyHyperConnect.Views;

namespace OhMyHyperConnect;

public sealed partial class MainWindow
{
    private ExplorerMenuSettings? _explorerMenu;
    private DispatcherQueueTimer? _explorerLaunchTimer;
    private readonly List<string> _launchPaths = [];
    private readonly HashSet<string> _launchSeen = new(StringComparer.OrdinalIgnoreCase);
    private int _launchCharacters;
    private long _firstLaunchTick;
    private bool _launchOverflow;

    private void InitializeExplorerMenu()
    {
        _explorerMenu = new ExplorerMenuSettings(_lifetime.Token);
        _settings.SystemSettings.Children.Add(_explorerMenu.View);
    }

    // 经典菜单可能为每个文件启动一次进程。首次启动和 AppInstance 重定向均在窗口线程合并。
    private void HandleExplorerLaunch(DesktopLaunch launch)
    {
        if (launch.Paths.Length == 0)
        {
            BringToFront();
            if (launch.Error != null) ViewModel.Error = launch.Error;
            return;
        }
        // 无托盘的冷启动需要保留一个可返回的主窗口。
        if (_tray == null && !AppWindow.IsVisible) BringToFront();

        if (_explorerLaunchTimer == null)
        {
            _firstLaunchTick = Environment.TickCount64;
            _explorerLaunchTimer = DispatcherQueue.CreateTimer();
            _explorerLaunchTimer.IsRepeating = false;
            _explorerLaunchTimer.Tick += FlushExplorerLaunch;
        }
        _explorerLaunchTimer.Stop();
        foreach (var path in launch.Paths)
        {
            if (_launchOverflow) break;
            if (!_launchSeen.Add(path)) continue;
            _launchCharacters += path.Length;
            if (_launchPaths.Count == DesktopLaunch.MaxPaths || _launchCharacters > DesktopLaunch.MaxPathCharacters)
            {
                _launchOverflow = true;
                break;
            }
            _launchPaths.Add(path);
        }

        // 等待连续激活结束，持续收到选择时也要及时交给现有待发清单。
        var remaining = 1000 - (Environment.TickCount64 - _firstLaunchTick);
        if (remaining <= 0)
        {
            FlushExplorerLaunch(_explorerLaunchTimer, null);
            return;
        }
        _explorerLaunchTimer.Interval = TimeSpan.FromMilliseconds(Math.Min(remaining, 250));
        _explorerLaunchTimer.Start();
    }

    private void FlushExplorerLaunch(DispatcherQueueTimer sender, object? args)
    {
        if (sender != _explorerLaunchTimer) return;
        var overflow = _launchOverflow;
        var paths = overflow ? Array.Empty<string>() : _launchPaths.ToArray();
        CancelExplorerLaunch();
        if (_closing) return;
        _ = PreviewDesktopFilesAsync(paths, overflow ? DesktopLaunch.TooManyPaths : null, fromLaunch: true);
    }

    private void CancelExplorerLaunch()
    {
        if (_explorerLaunchTimer == null) return;
        _explorerLaunchTimer.Stop();
        _explorerLaunchTimer.Tick -= FlushExplorerLaunch;
        _explorerLaunchTimer = null;
        _launchPaths.Clear();
        _launchSeen.Clear();
        _launchCharacters = 0;
        _launchOverflow = false;
    }

    private Task CloseExplorerMenuAsync()
    {
        CancelExplorerLaunch();
        return _explorerMenu?.PendingSave ?? Task.CompletedTask;
    }
}
