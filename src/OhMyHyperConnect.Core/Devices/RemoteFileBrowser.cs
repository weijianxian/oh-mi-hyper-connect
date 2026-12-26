using System.Globalization;

namespace OhMyHyperConnect.Core.Devices;

public enum RemoteFileOrder { Default, NameAscending, NameDescending, Newest, Oldest, Largest, Smallest }

public sealed record RemoteFileFilter(string Name = "", RemoteFileOrder Order = RemoteFileOrder.Default)
{
    internal static string PathKeyword(string value) => value.Replace('\\', '/').TrimStart('/');

    internal IReadOnlyList<RemoteFileEntry> Apply(IReadOnlyList<RemoteFileEntry> entries, CancellationToken token,
        RemoteFileCategory category = RemoteFileCategory.Folders) =>
        Apply(entries, token, category != RemoteFileCategory.Folders);

    internal IReadOnlyList<RemoteFileEntry> Apply(IReadOnlyList<RemoteFileEntry> entries, CancellationToken token,
        bool includePath)
    {
        if (Name.Length == 0 && Order == RemoteFileOrder.Default) return entries;
        // 分类清单包含完整的共享相对路径。查找词仅用于本地匹配，不参与导航或下载寻址。
        var keyword = includePath ? PathKeyword(Name) : Name;
        var matches = entries.Where(item =>
        {
            token.ThrowIfCancellationRequested();
            var value = includePath ? item.RelativePath : item.Name;
            return value.Contains(keyword, StringComparison.CurrentCultureIgnoreCase);
        });
        if (Order == RemoteFileOrder.Default) return Array.AsReadOnly(matches.ToArray());

        var names = StringComparer.Create(CultureInfo.CurrentCulture,
            CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
        var grouped = matches.OrderByDescending(item => item.IsFolder);
        var sorted = Order switch
        {
            RemoteFileOrder.NameAscending => grouped.ThenBy(item => item.Name, names),
            RemoteFileOrder.NameDescending => grouped.ThenByDescending(item => item.Name, names),
            RemoteFileOrder.Newest => grouped.ThenByDescending(item => item.Modified).ThenBy(item => item.Name, names),
            RemoteFileOrder.Oldest => grouped.ThenBy(item => item.Modified == null)
                .ThenBy(item => item.Modified).ThenBy(item => item.Name, names),
            RemoteFileOrder.Largest => grouped.ThenByDescending(item => item.Size).ThenBy(item => item.Name, names),
            RemoteFileOrder.Smallest => grouped.ThenBy(item => item.Size).ThenBy(item => item.Name, names),
            _ => throw new ArgumentOutOfRangeException(nameof(Order))
        };
        return Array.AsReadOnly(sorted.ToArray());
    }
}

public sealed record RemoteFilePage(int RootIndex, RemoteFileCategory Category, RemoteFileEntry? Folder,
    RemoteFileEntry? Parent, RemoteFileListing Listing, RemoteFileFilter Filter, IReadOnlyList<RemoteFileEntry> Visible)
{
    // 从共享根的直接子目录到当前目录，保留每次进入时手机返回的原对象。根目录本身由 RootIndex 表示。
    public IReadOnlyList<RemoteFileEntry> FolderPath { get; internal init; } = [];
    // 查找期间保留原浏览位置以便返回，Listing 和 Visible 只包含本次匹配的原条目。
    public RemoteFileSearch? Search { get; internal init; }
    public bool IncludesPaths => Search != null || Category != RemoteFileCategory.Folders;

    internal IReadOnlyList<RemoteFileEntry> PathTo(int depth) =>
        Array.AsReadOnly(FolderPath.Take(depth).ToArray());
}

/// <summary>一次手机授权只保留当前列表与返回路径。窗口和传输层共享取消信号。</summary>
public sealed partial class RemoteFileBrowser
{
    private readonly SemaphoreSlim _operation = new(1, 1);
    private IRemoteFileSource? _source;
    private RemoteFilePage? _page;
    private HashSet<RemoteFileEntry>? _visible;

    private RemoteFileBrowser(IRemoteFileSource source, CancellationToken lifetime)
    {
        _source = source;
        var roots = source.Roots.ToArray();
        if (roots.Length == 0 || !roots.All(RemoteFilePath.ValidRoot))
            throw new RemoteFileException("手机未提供有效的共享目录。");
        Roots = Array.AsReadOnly(roots);
        SupportsPreview = source is IRemoteFilePreviewSource;
        Closed = lifetime;
    }

    public IReadOnlyList<string> Roots { get; }
    public bool SupportsPreview { get; }
    public CancellationToken Closed { get; }

    internal static async Task RunAsync(IRemoteFileSource source, IProgress<RemoteFileBrowser> ready,
        CancellationToken token)
    {
        var browser = new RemoteFileBrowser(source, token);
        try
        {
            token.ThrowIfCancellationRequested();
            ready.Report(browser);
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            // 先等已领取的读操作退出，随后 transport 才能销毁共享连接和本次凭据。
            await browser._operation.WaitAsync().ConfigureAwait(false);
            browser._source = null;
            browser._page = null;
            browser._visible = null;
            browser._operation.Release();
        }
    }

    public Task<RemoteFilePage> ListAsync(RemoteFileCategory category, RemoteFileEntry? folder,
        CancellationToken cancellationToken) => ListAsync(category, folder, null, cancellationToken);

    public Task<RemoteFilePage> OpenRootAsync(int rootIndex, CancellationToken cancellationToken) =>
        ListAsync(RemoteFileCategory.Folders, null, rootIndex, cancellationToken);

    public Task<RemoteFilePage> OpenAncestorAsync(RemoteFilePage page, int depth,
        CancellationToken cancellationToken) => ExecuteAsync((source, token) =>
    {
        // 在取得串行读取权后复核页面，旧窗口或旧共享的层级下标不能用于当前路径。
        if (!ReferenceEquals(page, _page) || page.IncludesPaths ||
            depth < 0 || depth >= page.FolderPath.Count)
            throw new RemoteFileException("文件夹已变化，请重新选择。");
        return ReadPageAsync(source, page.RootIndex, page.Category, page.PathTo(depth), token);
    }, cancellationToken);

    private Task<RemoteFilePage> ListAsync(RemoteFileCategory category, RemoteFileEntry? folder,
        int? selectedRoot, CancellationToken cancellationToken) => ExecuteAsync((source, token) =>
    {
        var rootIndex = selectedRoot ?? _page?.RootIndex ?? 0;
        if (rootIndex < 0 || rootIndex >= Roots.Count)
            throw new RemoteFileException("手机共享目录已变化，请重新连接。");
        if (rootIndex != 0 && category != RemoteFileCategory.Folders)
            throw new RemoteFileException("手机仅提供默认共享的分类清单。");
        if (!Enum.IsDefined(category) || folder != null && (category != RemoteFileCategory.Folders ||
            !folder.IsFolder || _page is not { Search: null } ||
            folder != _page.Folder && folder != _page.Parent && !IsVisible(folder)))
            throw new RemoteFileException("文件夹已变化，请重新选择。");

        IReadOnlyList<RemoteFileEntry> path = [];
        if (folder != null && _page != null)
        {
            if (folder == _page.Folder) path = _page.FolderPath;
            else if (folder == _page.Parent) path = _page.PathTo(_page.FolderPath.Count - 1);
            else path = Array.AsReadOnly<RemoteFileEntry>([.. _page.FolderPath, folder]);
        }
        return ReadPageAsync(source, rootIndex, category, path, token);
    }, cancellationToken);

    private async Task<RemoteFilePage> ReadPageAsync(IRemoteFileSource source, int rootIndex,
        RemoteFileCategory category, IReadOnlyList<RemoteFileEntry> path, CancellationToken token,
        RemoteFileFilter? restoreFilter = null)
    {
        var folder = path.Count == 0 ? null : path[^1];
        var response = await source.ListAsync(rootIndex, folder, category, token).ConfigureAwait(false);
        var listing = ValidateListing(response, category, folder, token);
        var filter = restoreFilter ?? (_page is { Search: null } previous && rootIndex == previous.RootIndex &&
            category == previous.Category && folder == previous.Folder ? previous.Filter : new RemoteFileFilter());
        var visible = filter.Apply(listing.Entries, token, category);
        token.ThrowIfCancellationRequested();
        _visible = null;
        return _page = new RemoteFilePage(rootIndex, category, folder, path.Count > 1 ? path[^2] : null,
            listing, filter, visible) { FolderPath = path };
    }

    private static RemoteFileListing ValidateListing(RemoteFileListing response, RemoteFileCategory category,
        RemoteFileEntry? folder, CancellationToken token)
    {
        if (response.Skipped is < 0 or > 100_000 || response.Entries.Count > 100_000 - response.Skipped)
            throw new RemoteFileException("手机文件列表过大或无效。");

        // 固定本次读取的条目引用，避免后续请求改写可下载的集合。
        var entries = new List<RemoteFileEntry>(response.Entries.Count);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long characters = 0;
        int skipped = response.Skipped;
        foreach (var entry in response.Entries)
        {
            token.ThrowIfCancellationRequested();
            bool valid = category == RemoteFileCategory.Folders
                ? RemoteFilePath.IsDirectChild(folder, entry)
                : !entry.IsFolder && RemoteFilePath.ValidPath(entry.RelativePath);
            if (!valid || entry.Size < 0 || !paths.Add(entry.RelativePath))
            {
                skipped = checked(skipped + 1);
                continue;
            }
            characters += entry.RelativePath.Length;
            if (characters > 16 * 1024 * 1024)
                throw new RemoteFileException("手机文件列表过大。");
            entries.Add(entry);
        }
        return new RemoteFileListing(entries.AsReadOnly(), skipped);
    }

    public Task<RemoteFilePage> FilterAsync(RemoteFilePage page, RemoteFileFilter filter,
        CancellationToken cancellationToken) => ExecuteAsync((_, token) =>
    {
        if (!ReferenceEquals(_page, page)) throw new RemoteFileException("文件列表已变化，请重新查找。");
        var limit = page.IncludesPaths ? 4096 : 255;
        if (!Enum.IsDefined(filter.Order) || filter.Name.Length > limit)
            throw new RemoteFileException("请检查查找内容和排序方式。");
        // 始终从本次手机返回的完整列表查找。保留条目身份，同名文件仍可单独选择。
        var visible = filter.Apply(page.Listing.Entries, token, page.IncludesPaths);
        token.ThrowIfCancellationRequested();
        _visible = null;
        var filtered = page with { Filter = filter, Visible = visible };
        _page = filtered;
        return Task.FromResult(filtered);
    }, cancellationToken);

    private bool IsVisible(RemoteFileEntry entry)
    {
        if (_page == null) return false;
        // 一次全选可覆盖整页，避免逐个下载时反复线性扫描列表。
        _visible ??= new HashSet<RemoteFileEntry>(_page.Visible, ReferenceEqualityComparer.Instance);
        return _visible.Contains(entry);
    }

    private int FileRoot(RemoteFileEntry file)
    {
        if (file.IsFolder || _page == null || !IsVisible(file))
            throw new RemoteFileException("文件列表已变化，请重新选择。");
        return _page.RootIndex;
    }

    public Task<RemoteFilePreview> ReadPreviewAsync(RemoteFilePage page, RemoteFileEntry file,
        CancellationToken cancellationToken) => ExecuteAsync((source, token) =>
    {
        if (!ReferenceEquals(page, _page)) throw new RemoteFileException("文件列表已变化，请重新选择。");
        if (source is not IRemoteFilePreviewSource preview)
            throw new RemoteFileException("当前连接不支持预览。");
        return RemoteFilePreview.ReadAsync(preview, FileRoot(file), file, token);
    }, cancellationToken);

    public Task<string> DownloadAsync(RemoteFileEntry file, string directory, IProgress<long> progress,
        CancellationToken cancellationToken) => DownloadAsync(null, file, directory, progress, cancellationToken);

    public Task<string> DownloadAsync(RemoteFilePage? page, RemoteFileEntry file, string directory,
        IProgress<long> progress, CancellationToken cancellationToken) => ExecuteAsync((source, token) =>
    {
        if (page != null && !ReferenceEquals(page, _page))
            throw new RemoteFileException("文件列表已变化，请重新选择。");
        int rootIndex = FileRoot(file);
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new RemoteFileException("请选择有效的保存文件夹。");
        return source.DownloadAsync(rootIndex, file, directory, progress, token);
    }, cancellationToken);

    private async Task<T> ExecuteAsync<T>(Func<IRemoteFileSource, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        Closed.ThrowIfCancellationRequested();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Closed, cancellationToken);
        await _operation.WaitAsync(request.Token).ConfigureAwait(false);
        try
        {
            // 大列表的校验、查找和排序在后台执行，关闭时等待当前操作退出。
            return await Task.Run(() => action(_source ?? throw new ObjectDisposedException(nameof(RemoteFileBrowser)),
                request.Token), request.Token).ConfigureAwait(false);
        }
        finally { _operation.Release(); }
    }
}
