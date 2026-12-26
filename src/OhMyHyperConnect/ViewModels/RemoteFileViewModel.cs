using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

internal sealed record RemoteFileDownloadItem(RemoteFileEntry Entry, string? SavedName, string? Failure);

internal sealed record RemoteFileDownloadResult(string Folder, IReadOnlyList<RemoteFileDownloadItem> Items,
    int Saved, int Failed, bool Canceled)
{
    internal string Summary
    {
        get
        {
            int pending = Items.Count - Saved - Failed;
            string prefix = Canceled ? "已取消，" : pending > 0 ? "已停止，" : "";
            string summary = $"{prefix}已保存 {Saved:N0} 项";
            if (Failed > 0) summary += $"，失败 {Failed:N0} 项";
            if (pending > 0) summary += $"，未完成 {pending:N0} 项";
            return summary;
        }
    }
}

internal sealed class RemoteFileViewModel(DeviceSession session)
{
    internal static IReadOnlyList<string> CategoryNames { get; } =
        Array.AsReadOnly<string>(["文件夹", "图片", "视频", "文档", "音频", "压缩包"]);
    private const int DiskFull = unchecked((int)0x80070070);
    private const int HandleDiskFull = unchecked((int)0x80070027);
    private CancellationTokenSource? _connection;
    private CancellationTokenSource? _operation;
    private Task _cancelConnection = Task.CompletedTask;
    private Task _cancelOperation = Task.CompletedTask;
    private RemoteFileBrowser? _browser;
    private bool _loadingPreview;
    private Action? _navigateAfterPreview;
    private bool _stopped;

    internal event Action? Changed;
    internal event Action? ActivationRequested;
    internal RemoteFilePage? Page { get; private set; }
    internal RemoteFileDownloadResult? Result { get; private set; }
    internal IReadOnlyList<string> Roots => Connected ? _browser!.Roots : Array.Empty<string>();
    internal string Status { get; private set; } = "";
    internal double? Percent { get; private set; }
    internal bool Connected => _browser is { Closed.IsCancellationRequested: false };
    internal bool SupportsPreview => _browser?.SupportsPreview == true;
    internal bool Searching { get; private set; }
    internal bool Busy => _operation != null || _connection != null && !Connected;
    internal bool CanNavigate => !_stopped && Connected &&
        (_operation == null || _loadingPreview && !_operation.IsCancellationRequested);

    internal void Activate() => ActivationRequested?.Invoke();

    internal void Connect()
    {
        if (_stopped || _connection != null || _operation != null) return;
        DiagnosticLog.Info("RemoteFiles", "开始连接手机文件服务。");
        _connection = new CancellationTokenSource();
        _ = ConnectAsync(_connection);
    }

    private async Task ConnectAsync(CancellationTokenSource connection)
    {
        bool Current() => !_stopped && _connection == connection && !connection.IsCancellationRequested;
        CancellationTokenRegistration revoked = default;
        IProgress<RemoteFileBrowser> clear = new Progress<RemoteFileBrowser>(browser =>
        {
            if (!Current() || browser != _browser) return;
            Page = null;
            Result = null;
            SetStatus("手机文件连接已结束。");
        });
        var progress = new Progress<RemoteFileAccess>(stage =>
        {
            if (!Current() || _browser != null) return;
            SetStatus(stage switch
            {
                RemoteFileAccess.WaitingForPhone => "请在手机上允许访问文件。",
                RemoteFileAccess.ConfirmTrust => "请在手机上完成信任验证。",
                _ => "正在打开手机共享目录…"
            });
        });
        var ready = new Progress<RemoteFileBrowser>(browser =>
        {
            if (!Current() || browser.Closed.IsCancellationRequested) return;
            _browser = browser;
            revoked = browser.Closed.Register(() => clear.Report(browser));
            List(RemoteFileCategory.Folders);
        });

        SetStatus("正在连接手机文件服务…");
        string message = "手机文件连接已结束。";
        try
        {
            await session.RunRemoteFilesAsync(progress, ready, connection.Token);
        }
        catch (Exception error)
        {
            DiagnosticLog.Exception("RemoteFiles", "连接手机文件服务失败", error);
            message = connection.IsCancellationRequested ? "已取消连接。" : error switch
            {
                RemoteFileException or TransferDeviceUnavailableException => error.Message,
                TimeoutException => "等待手机授权超时，请重新连接。",
                OperationCanceledException or ObjectDisposedException => "设备已离线。",
                _ => "无法连接手机文件服务，请检查手机的互联互通设置。"
            };
        }
        finally
        {
            await _cancelConnection.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext |
                ConfigureAwaitOptions.SuppressThrowing);
            _cancelConnection = Task.CompletedTask;
            revoked.Dispose();
            _connection = null;
            _browser = null;
            Page = null;
            Result = null;
            Percent = null;
            connection.Dispose();
            SetStatus(message);
            DiagnosticLog.Info("RemoteFiles", "手机文件连接结束。");
        }
    }

    internal void List(RemoteFileCategory category, RemoteFileEntry? folder = null) =>
        LoadPage("正在读取…", (browser, token) => browser.ListAsync(category, folder, token));

    internal void OpenRoot(int rootIndex) =>
        LoadPage("正在打开共享目录…", (browser, token) => browser.OpenRootAsync(rootIndex, token));

    internal void OpenAncestor(RemoteFilePage page, int depth)
    {
        if (!ReferenceEquals(page, Page) || depth < 0 || depth >= page.FolderPath.Count) return;
        LoadPage("正在读取…", (browser, token) => browser.OpenAncestorAsync(page, depth, token));
    }

    internal void Filter(RemoteFilePage page, RemoteFileFilter filter)
    {
        if (!ReferenceEquals(page, Page) || page.Filter == filter) return;
        LoadPage("正在查找和排序…", (browser, token) => browser.FilterAsync(page, filter, token));
    }

    internal void Search(RemoteFilePage page, string query, RemoteFileFilter filter)
    {
        if (!ReferenceEquals(page, Page) || page.RootIndex != 0) return;
        LoadPage("正在跨分类查找…", (browser, token) =>
        {
            Searching = true;
            var progress = new Progress<RemoteFileCategory>(category =>
            {
                if (_stopped || token.IsCancellationRequested || _operation?.Token != token ||
                    browser != _browser || !ReferenceEquals(page, Page)) return;
                SetStatus($"正在查找{CategoryNames[(int)category]} · {(int)category}/{RemoteFileSearch.Categories.Count}");
            });
            return browser.SearchAsync(page, query, filter, progress, token);
        });
    }

    internal void ReturnFromSearch(RemoteFilePage page)
    {
        if (!ReferenceEquals(page, Page) || page.Search == null) return;
        LoadPage("正在返回原列表…", (browser, token) => browser.ReturnFromSearchAsync(page, token));
    }

    private void LoadPage(string message, Func<RemoteFileBrowser, CancellationToken, Task<RemoteFilePage>> load)
    {
        if (!CanNavigate || _browser == null) return;
        if (_operation != null)
        {
            // 只有预览可被导航打断。等旧读取和解码释放后再启动本次导航。
            _navigateAfterPreview = () => LoadPage(message, load);
            _cancelOperation = _operation.CancelAsync();
            SetStatus("正在关闭预览…");
            return;
        }
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_browser.Closed);
        _ = ExecuteAsync(_browser, _operation, message, async (browser, token) =>
        {
            var page = await load(browser, token);
            if (_stopped || browser != _browser || browser.Closed.IsCancellationRequested) return "";
            Page = page;
            Result = null;
            return PageSummary(page);
        });
    }

    private static string PageSummary(RemoteFilePage page)
    {
        var count = page.Visible.Count;
        var skipped = page.Listing.Skipped;
        if (page.Search is { } search)
        {
            int total = RemoteFileSearch.Categories.Count;
            int read = total - search.Unavailable.Count;
            if (read == 0) return search.TimedOut ? "读取手机分类超时，请重试或按文件夹浏览。"
                : "无法读取手机分类，请检查手机权限或按文件夹浏览。";
            var result = page.Filter.Name.Length > 0 ? $"筛选后 {count:N0} / {page.Listing.Entries.Count:N0} 项"
                : count == 0 ? "没有匹配的文件" : $"匹配 {count:N0} 项";
            var message = $"已查 {read}/{total} 类 · {result}";
            if (search.Unavailable.Count > 0)
            {
                string names = string.Join("、", search.Unavailable.Select(category => CategoryNames[(int)category]));
                message += $" · 未读取{names}";
                if (search.TimedOut) message += "（部分请求超时）";
            }
            if (search.Limited) message += $" · 已达 {RemoteFileSearch.MaxResults} 项上限，请缩小查找范围";
            return skipped > 0 ? $"{message} · 已跳过 {skipped:N0} 项" : message;
        }
        var summary = count > 0 ? $"{count:N0} 项" : page.Category == RemoteFileCategory.Folders
            ? "此文件夹没有可显示的项目。" : "此分类没有可显示的文件。";
        if (page.Filter.Name.Length > 0)
            summary = count == 0 ? "没有匹配的名称。" : $"匹配 {count:N0} / {page.Listing.Entries.Count:N0} 项";
        return skipped > 0 ? $"{summary} · 已跳过 {skipped:N0} 项" : summary;
    }

    internal Task PreviewAsync(RemoteFilePage page, RemoteFileEntry file,
        Func<RemoteFilePreview, CancellationToken, Task> display)
    {
        if (_stopped || Busy || _browser == null || !Connected || !SupportsPreview ||
            !ReferenceEquals(page, Page) || file.IsFolder) return Task.CompletedTask;

        _loadingPreview = true;
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_browser.Closed);
        return ExecuteAsync(_browser, _operation, $"正在读取预览 · {file.Name}", async (browser, token) =>
        {
            using var preview = await browser.ReadPreviewAsync(page, file, token);
            token.ThrowIfCancellationRequested();
            if (_stopped || browser != _browser || !Connected || !ReferenceEquals(page, Page)) return "";
            await display(preview, token);
            return PageSummary(page);
        });
    }

    internal void Download(RemoteFilePage page, IReadOnlyList<RemoteFileEntry> selection,
        Func<CancellationToken, Task<string?>> chooseFolder)
    {
        if (_stopped || Busy || _browser == null || !Connected || !ReferenceEquals(page, Page) ||
            selection.Count == 0 || selection.Count > page.Visible.Count) return;

        // 按当前显示顺序固定本批清单。只接受本页原始文件对象，目录不会触发递归读取。
        var selected = new HashSet<RemoteFileEntry>(selection.Where(entry => !entry.IsFolder),
            ReferenceEqualityComparer.Instance);
        var files = page.Visible.Where(selected.Contains).ToArray();
        if (files.Length == 0 || files.Length != selected.Count) return;

        _operation = CancellationTokenSource.CreateLinkedTokenSource(_browser.Closed);
        _ = ExecuteAsync(_browser, _operation, "请选择保存文件夹。", async (browser, token) =>
        {
            string? directory = await chooseFolder(token);
            token.ThrowIfCancellationRequested();
            if (directory == null) return "已取消下载。";
            Result = null;
            return await DownloadAsync(browser, page, files, directory, token);
        });
    }

    private async Task<string> DownloadAsync(RemoteFileBrowser browser, RemoteFilePage page,
        RemoteFileEntry[] files, string directory, CancellationToken token)
    {
        var saved = new List<RemoteFileDownloadItem>();
        var failures = new List<RemoteFileDownloadItem>();
        foreach (var entry in files)
        {
            if (token.IsCancellationRequested) break;
            int completed = saved.Count + failures.Count;
            void Report(long bytes)
            {
                if (_stopped || token.IsCancellationRequested || _operation?.Token != token ||
                    completed != saved.Count + failures.Count) return;
                if (bytes < 0 || bytes > entry.Size) return;
                double fraction = entry.Size == 0 ? 0 : Math.Min(0.99, (double)bytes / entry.Size);
                Percent = (completed + fraction) * 100d / files.Length;
                string count = files.Length > 1 ? $" {completed + 1}/{files.Length}" : "";
                if (failures.Count > 0) count += $"，失败 {failures.Count:N0} 项";
                SetStatus($"正在下载{count} · {entry.Name} · {FileItem.FormatSize(bytes)} / {FileItem.FormatSize(entry.Size)}");
            }

            Report(0);
            try
            {
                var target = await browser.DownloadAsync(page, entry, directory, new Progress<long>(Report), token);
                // 无覆盖移动一旦成功，即使此时用户取消，也要把实际文件名记入已保存项。
                saved.Add(new RemoteFileDownloadItem(entry, Path.GetFileName(target), null));
            }
            catch (Exception) when (token.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                failures.Add(new RemoteFileDownloadItem(entry, null, FailureMessage(error)));
                // 保存目录被移除、无法写入或磁盘空间耗尽时，后面的文件交给用户重选位置。
                if (error is DirectoryNotFoundException or DriveNotFoundException or UnauthorizedAccessException or
                    IOException { HResult: DiskFull or HandleDiskFull }) break;
            }
        }

        if (_stopped || browser != _browser || browser.Closed.IsCancellationRequested) return "";
        int finished = saved.Count + failures.Count;
        var pending = files.Skip(finished).Select(entry => new RemoteFileDownloadItem(entry, null, null));
        Result = new RemoteFileDownloadResult(directory, [.. failures, .. pending, .. saved], saved.Count,
            failures.Count, token.IsCancellationRequested && finished < files.Length);
        if (files.Length == 1 && saved.Count == 1) return $"已保存到 {Path.Combine(directory, saved[0].SavedName!)}";
        if (files.Length == 1 && failures.Count == 1) return $"{files[0].Name} · {failures[0].Failure}";
        return Result.Summary;
    }

    private static string FailureMessage(Exception error) => error switch
    {
        RemoteFileException => error.Message,
        TimeoutException or OperationCanceledException => "手机响应超时，请重试。",
        UnauthorizedAccessException => "无法写入该文件夹，请选择其他位置。",
        DirectoryNotFoundException or DriveNotFoundException => "保存位置已不可用，请重新选择。",
        InvalidDataException => "文件名或内容校验失败，请刷新后重试。",
        PathTooLongException => "保存路径过长，请选择较短的路径。",
        IOException { HResult: DiskFull or HandleDiskFull } => "保存位置的可用空间不足。",
        IOException => "读写文件失败，请检查手机连接和保存位置。",
        _ => "操作失败，请关闭窗口后重新连接。"
    };

    private async Task ExecuteAsync(RemoteFileBrowser browser, CancellationTokenSource request, string message,
        Func<RemoteFileBrowser, CancellationToken, Task<string>> action)
    {
        SetStatus(message);
        try { message = await action(browser, request.Token); }
        catch (Exception error)
        {
            message = request.IsCancellationRequested
                ? Searching ? "已取消查找。" : "操作已取消。"
                : FailureMessage(error);
        }
        finally
        {
            await _cancelOperation.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext |
                ConfigureAwaitOptions.SuppressThrowing);
            _cancelOperation = Task.CompletedTask;
            _operation = null;
            _loadingPreview = false;
            Searching = false;
            var navigate = _navigateAfterPreview;
            _navigateAfterPreview = null;
            Percent = null;
            request.Dispose();
            if (!_stopped && browser == _browser && !browser.Closed.IsCancellationRequested)
            {
                if (navigate != null) navigate();
                else SetStatus(message);
            }
            else if (!_stopped) Changed?.Invoke();
        }
    }

    private void SetStatus(string message)
    {
        Status = message;
        if (!_stopped) Changed?.Invoke();
    }

    internal void Cancel()
    {
        _navigateAfterPreview = null;
        var active = _operation ?? _connection;
        if (active == null || active.IsCancellationRequested) return;
        if (_operation != null) _cancelOperation = active.CancelAsync();
        else _cancelConnection = active.CancelAsync();
        SetStatus("正在取消…");
    }

    internal void Stop()
    {
        DiagnosticLog.Info("RemoteFiles", "停止手机文件窗口。");
        _stopped = true;
        _navigateAfterPreview = null;
        Page = null;
        Result = null;
        if (_operation is { IsCancellationRequested: false }) _cancelOperation = _operation.CancelAsync();
        if (_connection is { IsCancellationRequested: false }) _cancelConnection = _connection.CancelAsync();
    }
}
