namespace OhMyHyperConnect.Core.Devices;

public sealed record RemoteFileSearch(string Query, RemoteFileFilter OriginalFilter,
    IReadOnlyList<RemoteFileCategory> Unavailable, bool TimedOut, bool Limited)
{
    public const int MaxResults = 500;
    public static IReadOnlyList<RemoteFileCategory> Categories { get; } = Array.AsReadOnly<RemoteFileCategory>(
        [RemoteFileCategory.Images, RemoteFileCategory.Videos, RemoteFileCategory.Documents,
            RemoteFileCategory.Audio, RemoteFileCategory.Archives]);

    public static bool IsValidQuery(string query) => query.Length is > 0 and <= 4096 &&
        query.Any(c => c is not ('/' or '\\') && !char.IsWhiteSpace(c));
}

public sealed partial class RemoteFileBrowser
{
    public Task<RemoteFilePage> SearchAsync(RemoteFilePage page, string query, RemoteFileFilter filter,
        IProgress<RemoteFileCategory> progress, CancellationToken cancellationToken) =>
        ExecuteAsync(async (source, token) =>
        {
            if (!ReferenceEquals(page, _page) || page.RootIndex != 0)
                throw new RemoteFileException("请在当前手机的默认共享中查找。");
            if (!RemoteFileSearch.IsValidQuery(query))
                throw new RemoteFileException("请输入文件名或相对路径。");
            if (!Enum.IsDefined(filter.Order) || filter.Name.Length > 4096)
                throw new RemoteFileException("请检查查找内容和排序方式。");

            string text = query.Trim();
            var matches = new SearchMatches(RemoteFileFilter.PathKeyword(text));
            var unavailable = new List<RemoteFileCategory>();
            bool timedOut = false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            foreach (var category in RemoteFileSearch.Categories)
            {
                token.ThrowIfCancellationRequested();
                if (timeout.IsCancellationRequested)
                {
                    timedOut = true;
                    unavailable.Add(category);
                    continue;
                }

                // 每类使用原有独占数据通道。仅在本机匹配，不跨分类保留完整清单。
                progress.Report(category);
                try
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    var response = await source.ListAsync(0, null, category, timeout.Token).ConfigureAwait(false);
                    timeout.Token.ThrowIfCancellationRequested();
                    var listing = ValidateListing(response, category, null, timeout.Token);
                    matches.Add(listing, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is RemoteFileException or UnauthorizedAccessException or IOException or InvalidDataException
                        or TimeoutException or OperationCanceledException)
                {
                    timedOut |= timeout.IsCancellationRequested || error is TimeoutException or OperationCanceledException;
                    unavailable.Add(category);
                }
            }

            var results = matches.Snapshot();
            var visible = filter.Apply(results.Entries, token, includePath: true);
            var search = new RemoteFileSearch(text, page.Search?.OriginalFilter ?? page.Filter,
                unavailable.AsReadOnly(), timedOut, matches.Limited);
            token.ThrowIfCancellationRequested();
            _visible = null;
            return _page = page with { Search = search, Listing = results, Filter = filter, Visible = visible };
        }, cancellationToken);

    public Task<RemoteFilePage> ReturnFromSearchAsync(RemoteFilePage page, CancellationToken cancellationToken) =>
        ExecuteAsync((source, token) =>
        {
            if (!ReferenceEquals(page, _page) || page.Search is not { } search)
                throw new RemoteFileException("查找结果已变化，请重新选择。");
            // 只保留原目录链及筛选条件，返回时重新读取，避免恢复已过期的下载清单。
            return ReadPageAsync(source, page.RootIndex, page.Category, page.FolderPath, token, search.OriginalFilter);
        }, cancellationToken);

    private sealed class SearchMatches(string keyword)
    {
        private readonly Dictionary<string, RemoteFileEntry?> _paths = new(StringComparer.OrdinalIgnoreCase);
        private int _skipped;
        internal bool Limited { get; private set; }

        internal void Add(RemoteFileListing listing, CancellationToken token)
        {
            _skipped += listing.Skipped;
            foreach (var entry in listing.Entries)
            {
                token.ThrowIfCancellationRequested();
                var path = entry.RelativePath;
                if (!path.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)) continue;
                if (_paths.TryGetValue(path, out var previous))
                {
                    // 保留冲突路径的空槽，即使已达上限也核对后续分类，避免重新加入旧版本。
                    _skipped++;
                    if (previous != null && (previous.Size != entry.Size || previous.Modified != entry.Modified))
                    {
                        _paths[path] = null;
                        _skipped++;
                    }
                }
                else if (_paths.Count < RemoteFileSearch.MaxResults) _paths.Add(path, entry);
                else Limited = true;
            }
        }

        internal RemoteFileListing Snapshot() =>
            new(Array.AsReadOnly(_paths.Values.OfType<RemoteFileEntry>().ToArray()), _skipped);
    }
}
