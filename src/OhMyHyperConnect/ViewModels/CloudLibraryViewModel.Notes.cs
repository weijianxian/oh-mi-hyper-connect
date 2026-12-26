using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

internal sealed partial class CloudLibraryViewModel
{
    // null 表示全部，空字符串表示未分类。刷新、验证时只保留筛选条件，名称取自新页。
    internal sealed record NoteFilter(string Query = "", string? FolderId = null, bool ByCreated = false)
    {
        internal CloudServiceItem[] Apply(CloudServicePage page)
        {
            var query = Query.Trim();
            return page.Items
                .Where(item => FolderId == null || (item.Note?.FolderId ?? "") == FolderId)
                .Where(item => query.Length == 0 || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
                .OrderByDescending(item => item.Note?.PinnedAt)
                .ThenByDescending(item => ByCreated ? item.Note?.Created ?? item.Modified : item.Modified)
                .ToArray();
        }
    }

    private NoteFilter _pageNoteOptions = new();
    private NoteFilter _resultNoteOptions = new();

    internal NoteFilter NoteOptions
    {
        get => PageSearch == null ? _pageNoteOptions : _resultNoteOptions;
        set
        {
            if (PageSearch == null) _pageNoteOptions = value;
            else _resultNoteOptions = value;
        }
    }

    internal Func<CloudLibrary, CloudServiceItem, CloudNoteImage, CancellationToken, Task>? ShowNoteImage { get; init; }

    internal bool CanUseNoteDetail(NoteDetail note) =>
        !IsBusy && ReferenceEquals(Note, note) && Library is { } library && Page is { } page &&
        CheckNoteVisibility(library, page, note.Item);

    internal void OpenNoteImage(NoteDetail note, CloudNoteImage image)
    {
        if (_noteRequest != null || note.Images?.Contains(image) != true || !CanUseNoteDetail(note) ||
            Page is not { } page || Library is not { } library || ShowNoteImage is not { } show) return;
        _work.RemoveAll(task => task.IsCompleted);
        _work.Add(PreviewAsync());

        async Task PreviewAsync()
        {
            // 与正文共用取消和退出等待流程。关闭预览后仍可继续选中并复制原文。
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ViewToken);
            _noteRequest = request;
            try
            {
                await show(library, note.Item, image, request.Token);
            }
            catch (Exception error)
            {
                if (_noteRequest != request || !ReferenceEquals(Note, note) ||
                    !IsCurrentNote(library, page, note.Item)) return;
                if (request.IsCancellationRequested && !InvalidatesNote(error)) return;
                if (!request.IsCancellationRequested &&
                    error is CloudEncryptionException { IsUnconfirmed: true, IsRoot: false } &&
                    TryReloadForReading(library, page, note.Item)) return;
                if (InvalidatesNote(error) || error is CloudEncryptionException or CloudVerificationRequiredException)
                    ReportNoteFailure(library, page, note.Item, error);
                else Message = "无法打开图片，请重试。";
            }
            finally
            {
                if (_noteRequest == request) _noteRequest = null;
            }
        }
    }

    private bool IsCurrentNote(CloudLibrary library, CloudServicePage page, CloudServiceItem item) =>
        !ViewToken.IsCancellationRequested && !library.Lifetime.IsCancellationRequested &&
        Service == CloudService.Notes && ReferenceEquals(library, Library) &&
        ReferenceEquals(page, Page) && page.Items.Any(entry => ReferenceEquals(entry, item));

    private bool CheckNoteVisibility(CloudLibrary library, CloudServicePage page, CloudServiceItem item,
        bool allowReload = true)
    {
        if (!IsCurrentNote(library, page, item)) return false;
        if (library.ReviewNotes(new CloudServicePage([item])).Items.Count > 0) return true;
        if (!allowReload || !TryReloadForReading(library, page, item))
            ReportNoteFailure(library, page, item, new CloudItemAccessException());
        return false;
    }

    private static bool InvalidatesNote(Exception error) => error is CloudItemAccessException or
        CloudEncryptionException { IsRoot: false } or CloudLoginRequiredException or InvalidDataException;

    private void WithdrawNote(CloudServicePage page, CloudServiceItem item, Exception error)
    {
        // 先核对请求所持的原对象，再撤下同一页中该 ID 的所有副本。
        if (Note?.Item.Id == item.Id) CloseNote();
        Page = page with
        {
            Items = page.Items.Where(entry => entry.Id != item.Id).ToArray(),
            ProtectedCount = page.ProtectedCount + (IsRestricted(error) ? 1 : 0)
        };
    }

    private void ReportNoteFailure(CloudLibrary library, CloudServicePage page, CloudServiceItem item, Exception error)
    {
        if (!IsCurrentNote(library, page, item) || !ReferenceEquals(Note?.Item, item)) return;
        var reason = FailureMessage(error, CloudService.Notes);
        if (InvalidatesNote(error))
        {
            IsError = true;
            Message = reason;
            WithdrawNote(page, item, error);
        }
        else Note = new NoteDetail(item, Error: reason,
            RequiresVerification: error is CloudVerificationRequiredException);
    }

    partial void OnPageChanged(CloudServicePage? value)
    {
        if (value == null) _pageNoteOptions = _resultNoteOptions = new();
    }

    internal delegate Task<string> SaveNoteFile(string folder, CloudServiceItem item, string markdown,
        CancellationToken token);

    internal Func<int, CancellationToken, Task<string?>>? PickNoteExportFolder { private get; init; }
    internal SaveNoteFile? SaveNoteMarkdown { private get; init; }
    internal Func<string, CloudServiceItem, CloudLibrary, CancellationToken, Task<CloudNoteSaveResult>>?
        SaveNoteArchive { private get; init; }
    internal Func<string, CloudLibrary, bool, ICloudNoteFolderExport>? CreateNoteFolderExport { private get; init; }
    internal bool CanExportNotes => PickNoteExportFolder != null && SaveNoteMarkdown != null;
    internal bool CanExportNoteArchives => CanExportNotes && SaveNoteArchive != null &&
        Library?.SupportsNoteArchives == true;
    internal bool CanGroupNotes => CanExportNotes && CreateNoteFolderExport != null;

    internal void ExportNotes(CloudServicePage page, IReadOnlyList<CloudServiceItem> selection,
        Action<CloudServiceItem>? onSaved = null, bool includeImages = false, bool byFolder = false)
    {
        if (!CanExportNotes || includeImages && !CanExportNoteArchives || byFolder && !CanGroupNotes ||
            Service != CloudService.Notes || Library is not { } library ||
            !ReferenceEquals(page, Page) || IsBusy || ViewToken.IsCancellationRequested) return;

        // 冻结本次选择，按页面顺序逐篇复核并写入。不能用同 ID 的对象替代原始条目。
        var selected = new HashSet<CloudServiceItem>(selection, ReferenceEqualityComparer.Instance);
        var items = NoteOptions.Apply(page).Where(selected.Contains).ToArray();
        if (items.Length == 0 || items.Length != selected.Count) return;
        if (_noteRequest != null) CloseNote();
        Start(token => ExportNotesAsync(library, items, onSaved, includeImages, byFolder, token));
    }

    private async Task ExportNotesAsync(CloudLibrary library, CloudServiceItem[] items,
        Action<CloudServiceItem>? onSaved, bool includeImages, bool byFolder, CancellationToken token)
    {
        var folder = await PickNoteExportFolder!(items.Length, token);
        token.ThrowIfCancellationRequested();
        if (folder == null) return;

        // 同一批次跨设备验证重试复用目录映射。目录句柄也在后台释放，取消后仍须等待清理。
        var grouped = byFolder
            ? await Task.Run(() => CreateNoteFolderExport!(folder, library, includeImages), token)
            : null;
        try
        {
            token.ThrowIfCancellationRequested();
            await SaveNoteBatchAsync(library, items, onSaved, includeImages, folder, grouped, token);
        }
        finally
        {
            if (grouped != null) await Task.Run(grouped.Dispose);
        }
    }

    private async Task SaveNoteBatchAsync(CloudLibrary library, CloudServiceItem[] items,
        Action<CloudServiceItem>? onSaved, bool includeImages, string folder, ICloudNoteFolderExport? grouped,
        CancellationToken token)
    {
        var view = ViewToken;
        var saved = 0;
        var restricted = 0;
        var failed = 0;
        int imageFiles = 0, skippedImages = 0, failedImages = 0;
        var partialFolders = new List<string>();
        var canceled = false;
        var prompted = false;
        string? lastPath = null;
        string? failure = null;
        var reloaded = false;
        while (saved + restricted + failed < items.Length)
        {
            if (token.IsCancellationRequested || Page is not { } page) break;
            if (!reloaded && NeedsNoteReload(library, page))
            {
                try
                {
                    page = await ReloadNotePageAsync(library, page, token);
                    token.ThrowIfCancellationRequested();
                    reloaded = true;
                }
                catch (Exception) when (token.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    failure = FailureMessage(error, CloudService.Notes);
                    break;
                }
            }
            var index = saved + restricted + failed;
            var selected = items[index];
            var item = reloaded ? MatchingNote(page, selected) : selected;
            if (item == null || !IsCurrentNote(library, page, item))
            {
                failed++;
                failure ??= "部分笔记已变更或无法确认访问权限，请刷新笔记后重试。";
                continue;
            }
            Message = $"正在导出笔记 {index + 1}/{items.Length}…";
            Task<CloudNoteSaveResult> SaveAsync() => Task.Run(async () =>
            {
                if (grouped != null)
                    return await grouped.SaveAsync(item, token).ConfigureAwait(false);
                if (includeImages)
                    return await SaveNoteArchive!(folder, item, library, token).ConfigureAwait(false);
                var markdown = await library.ReadNoteMarkdownAsync(item, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                library.CheckNoteExportAccess(item);
                var path = await SaveNoteMarkdown!(folder, item, markdown, token).ConfigureAwait(false);
                return new CloudNoteSaveResult(path);
            }, token);
            CloudNoteSaveResult exported;
            try
            {
                if (includeImages && saved + restricted + failed > 0) await Task.Delay(300, token);
                try
                {
                    exported = await SaveAsync();
                }
                catch (CloudVerificationRequiredException) when (!prompted && CanVerify)
                {
                    token.ThrowIfCancellationRequested();
                    prompted = true;
                    if (!await _verifyDevice!(library, CloudService.Notes, token))
                    {
                        token.ThrowIfCancellationRequested();
                        RequireNoteVerification(item);
                        canceled = true;
                        break;
                    }
                    token.ThrowIfCancellationRequested();
                    exported = await SaveAsync();
                }
            }
            catch (CloudEncryptionException error) when (!reloaded && !token.IsCancellationRequested &&
                error.IsUnconfirmed && !error.IsRoot && NeedsNoteReload(library, page))
            {
                // 本篇尚未提交。下一轮先重读原范围，仅重试这篇一次，保留先前已保存的文件。
                continue;
            }
            catch (Exception error) when (token.IsCancellationRequested && !InvalidatesNote(error))
            {
                break;
            }
            catch (Exception error)
            {
                // 用户点取消时可能已有撤权回执排在 UI 队列中。只处理原登录、原页面的回执。
                if (view.IsCancellationRequested || _request?.Token != token || !IsCurrentNote(library, page, item))
                    break;
                var reason = FailureMessage(error, CloudService.Notes);
                failure ??= reason;
                if (error is CloudVerificationRequiredException)
                {
                    restricted++;
                    RequireNoteVerification(item);
                }
                else if (InvalidatesNote(error))
                {
                    WithdrawNote(page, item, error);
                    if (IsRestricted(error)) restricted++;
                    else failed++;
                    if (error is CloudLoginRequiredException) break;
                }
                else
                {
                    failed++;
                    // 单篇内容异常不影响其他笔记。授权、网络或目录不可用时停止整批。
                    if (error is not CloudContentIntegrityException)
                    {
                        if (error is CloudEncryptionException { IsRoot: true } && ReferenceEquals(Note?.Item, item))
                            CloseNote();
                        failure = reason;
                        break;
                    }
                    if (ReferenceEquals(Note?.Item, item)) Note = new NoteDetail(item, Error: reason);
                }
                continue;
            }
            saved++;
            lastPath = exported.Path;
            imageFiles += exported.Images.Files;
            skippedImages += exported.Images.Skipped;
            failedImages += exported.Images.Failed;
            if (items.Length > 1 && exported.Images.Skipped + exported.Images.Failed > 0)
                partialFolders.Add(Path.GetRelativePath(folder, exported.Path));
            if (!view.IsCancellationRequested) onSaved?.Invoke(selected);
        }
        if (view.IsCancellationRequested) return;
        var result = new List<string>();
        if (canceled || token.IsCancellationRequested && saved + restricted + failed < items.Length)
            result.Add("已取消");
        if (saved > 0)
            result.Add(items.Length == 1 ? $"已导出到 {lastPath}" : $"已导出 {saved} 篇到 {folder}");
        if (includeImages && saved > 0) result.Add($"保存图片 {imageFiles} 张");
        if (skippedImages > 0) result.Add($"跳过 {skippedImages} 处图片（受限、格式不支持或超出上限）");
        if (failedImages > 0) result.Add($"图片读取或校验失败 {failedImages} 处");
        if (partialFolders.Count > 0)
        {
            var folders = string.Join("、", partialFolders.Take(3).Select(name => $"「{name}」"));
            var suffix = partialFolders.Count > 3 ? $"等 {partialFolders.Count} 篇" : "";
            result.Add($"{folders}{suffix}保留了未导出图片的文字标记");
        }
        else if (skippedImages + failedImages > 0) result.Add("对应位置保留图片标记");
        if (restricted > 0) result.Add($"受限 {restricted} 篇");
        if (failed > 0) result.Add($"失败 {failed} 篇");
        var remaining = items.Length - saved - restricted - failed;
        if (remaining > 0) result.Add($"未处理 {remaining} 篇");
        if (failure != null) result.Add(failure);
        Message = string.Join(" · ", result);
    }

    private void RequireNoteVerification(CloudServiceItem item)
    {
        if (ReferenceEquals(Note?.Item, item))
            Note = new NoteDetail(item, Error: "查看此内容需要验证设备。", RequiresVerification: true);
        else if (Page is { RequiresVerification: false } page)
            Page = page with { RequiresVerification = true };
    }
}
