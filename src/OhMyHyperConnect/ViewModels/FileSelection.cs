using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.ViewModels;

internal sealed class FileSelectionException(string message) : Exception(message);

/// <summary>将一次选择展开成协议支持的普通文件。整批检查通过后才修改设备的待发列表。</summary>
internal sealed class FileSelection
{
    private const int MaxFiles = 1000;
    internal const int MaxEntries = 10_000;
    internal const int MaxDepth = 128;
    private readonly List<FileItem> _files = [];
    private readonly List<InputResult> _inputs = [];
    private int _duplicates;
    private int _unavailable;
    private int _excluded;
    private int _changed;
    private int _empty;
    private bool _hasFolder;

    [Flags]
    internal enum Coverage
    {
        None = 0, Included = 1, InQueue = 2, Unavailable = 4, Excluded = 8, Empty = 16, Changed = 32
    }

    // 按原始输入顺序返回，重复项沿用首次展开结果。目录同时保留已读取和跳过两种状态。
    internal readonly record struct InputResult(string Path, Coverage Status)
    {
        internal bool HasFiles => (Status & (Coverage.Included | Coverage.InQueue)) != 0;
        internal bool Complete => HasFiles && (Status & (Coverage.Unavailable | Coverage.Excluded | Coverage.Changed)) == 0;
        internal string Reason => Status switch
        {
            _ when Status.HasFlag(Coverage.Changed) => "待发文件已变化，请移除旧文件后重新选择。",
            _ when Status.HasFlag(Coverage.Unavailable) => "无法读取，请检查文件路径、占用情况和权限。",
            _ when Status.HasFlag(Coverage.Excluded) => "已跳过链接、设备、隐藏或系统项目。",
            Coverage.Empty => "空文件夹无法发送。",
            _ => ""
        };
    }

    internal IReadOnlyList<InputResult> Inputs => _inputs;
    internal IReadOnlyList<FileItem> Files => _files;
    internal bool NeedsPreview => _hasFolder || _unavailable != 0 || _excluded != 0 || _changed != 0 ||
        _duplicates != 0 || HasSameName(_files);
    internal string Skipped
    {
        get
        {
            var reasons = new List<string>();
            if (_duplicates > 0) reasons.Add($"{_duplicates} 个重复项");
            if (_unavailable > 0) reasons.Add($"{_unavailable} 个无法读取的项目");
            if (_changed > 0) reasons.Add($"{_changed} 个与待发记录不符的文件");
            if (_excluded > 0) reasons.Add($"{_excluded} 个链接、设备、隐藏或系统项目");
            if (_empty > 0) reasons.Add($"{_empty} 个空文件夹");
            if (reasons.Count == 0) return "";
            return $"已跳过 {string.Join("、", reasons)}。" + (_changed > 0 ? "请移除待发列表中的旧文件后重新添加。" : "");
        }
    }

    internal static string Describe(IReadOnlyList<FileItem> files)
    {
        var text = files.Any(file => file.FromFolder) ? "文件夹按文件名平铺发送，目录层级和空文件夹会省略。" : "";
        if (HasSameName(files)) text += "含同名文件，请核对路径。重名由接收设备处理。";
        return text;
    }

    private static bool HasSameName(IReadOnlyList<FileItem> files) =>
        files.DistinctBy(file => file.FileName, StringComparer.OrdinalIgnoreCase).Count() < files.Count;

    internal static FileSelectionException TooManyEntries() =>
        new($"选择的目录或项目过多，单次最多检查 {MaxEntries} 项，请分批添加。");

    internal static FileSelectionException TooDeep() =>
        new($"目录层级超过 {MaxDepth} 层，请选择路径较短的文件或文件夹。");

    internal static FileSelection Read(IEnumerable<string> paths, IReadOnlyList<FileItem> queued,
        Action<FileItem>? remove, CancellationToken token, bool includeQueuedResults = false)
    {
        var selection = new FileSelection();
        var seen = new Dictionary<string, Coverage>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<(uint Volume, ulong Index)>();
        var queuedPaths = new Dictionary<string, FileItem>(StringComparer.OrdinalIgnoreCase);
        var queuedIds = new Dictionary<(uint Volume, ulong Index), FileItem>();
        var total = 0L;
        foreach (var file in queued)
        {
            queuedPaths[file.Path] = file;
            if (file.Source is { Index: not 0 } stamp) queuedIds[(stamp.Volume, stamp.Index)] = file;
            total = checked(total + file.Size);
        }
        var inspected = 0;
        var rootDepth = 0;
        using var sources = new FileSendSources();
        foreach (var path in paths)
        {
            var status = Visit(path, 0);
            selection._inputs.Add(new InputResult(path, status));
            if (status == Coverage.Empty) selection._empty++;
        }
        token.ThrowIfCancellationRequested();
        if (selection._files.Count == 0)
        {
            // 桌面候选清单还需要知道哪些文件已被目标的待发列表完整覆盖。
            if (includeQueuedResults && selection._inputs.Any(input => input.HasFiles)) return selection;
            if (selection._inputs.Count > 0 && selection._inputs.All(input => input.Complete))
                throw new FileSelectionException("所选文件已在待发送列表中。");
            throw new FileSelectionException("没有可发送的文件。" + selection.Skipped +
                (selection._unavailable > 0 ? "请检查文件路径、占用情况和访问权限。" : ""));
        }
        return selection;

        Coverage Visit(string path, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++inspected > MaxEntries) throw TooManyEntries();
            var status = Coverage.None;
            var fullPath = path;
            try
            {
                if (depth == 0)
                {
                    fullPath = Normalize(path);
                    var root = Path.GetPathRoot(fullPath)!;
                    rootDepth = fullPath == root ? 0 : 1 + fullPath.AsSpan(root.Length).Count('\\');
                }
                if (rootDepth + depth > MaxDepth) throw TooDeep();
                if (seen.TryGetValue(fullPath, out var previous))
                {
                    selection._duplicates++;
                    return previous;
                }
                if (depth == 0) sources.HoldParents(fullPath, token);
                var attributes = File.GetAttributes(fullPath);
                var existing = queuedPaths.GetValueOrDefault(fullPath);
                if (fullPath[^1] is ' ' or '.' ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    (depth != 0 && (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0))
                {
                    selection._excluded++;
                    return Coverage.Excluded;
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (existing != null) return Changed(fullPath);
                    selection._hasFolder = true;
                    sources.HoldDirectory(fullPath);
                    var first = selection._files.Count;
                    try
                    {
                        foreach (var child in Directory.EnumerateFileSystemEntries(fullPath))
                            status |= Visit(child, depth + 1);
                    }
                    finally
                    {
                        if (depth == 0) selection._files.Sort(first, selection._files.Count - first, ByPath);
                    }
                    if (status == Coverage.None) status = Coverage.Empty;
                    return seen[fullPath] = status;
                }

                var source = sources.HoldFile(fullPath);
                var identity = (source.Volume, source.Index);
                if (source.Index != 0) existing ??= queuedIds.GetValueOrDefault(identity);
                if (existing != null)
                {
                    // 旧队列中的路径可能已换成另一个文件，硬链接也须核对真正待发的路径。
                    if (source.Index == 0 || source != existing.Source) return Changed(fullPath);
                    if (existing.Path != fullPath)
                    {
                        sources.HoldParents(existing.Path, token);
                        if (sources.HoldFile(existing.Path) != source) return Changed(fullPath);
                    }
                    selection._duplicates++;
                    return seen[fullPath] = Coverage.InQueue;
                }
                if (source.Index != 0 && !identities.Add(identity))
                {
                    selection._duplicates++;
                    return seen[fullPath] = Coverage.Included;
                }
                if (queued.Count + selection._files.Count >= MaxFiles)
                    throw new FileSelectionException($"每批最多发送 {MaxFiles} 个文件，本次未添加，请分批选择。");
                if (source.Length > long.MaxValue - total)
                    throw new FileSelectionException("文件总大小超出范围，请分批选择。");
                total += source.Length;
                var file = new TransferFile(Path.GetFileName(fullPath), source.Length);
                selection._files.Add(new FileItem(file, fullPath, remove) { Source = source, FromFolder = depth > 0 });
                return seen[fullPath] = Coverage.Included;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                selection._unavailable++;
                // 枚举中断时，先前读到的子文件仍在本批。重复选择此目录也须保留不完整状态。
                status |= Coverage.Unavailable;
                if (!string.IsNullOrEmpty(fullPath)) seen[fullPath] = status;
                return status;
            }
        }

        Coverage Changed(string path)
        {
            selection._changed++;
            return seen[path] = Coverage.Changed;
        }
    }

    private static readonly IComparer<FileItem> ByPath = Comparer<FileItem>.Create(
        (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path));

    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            full.Contains(@".\", StringComparison.Ordinal) || full.Contains(@" \", StringComparison.Ordinal) ||
            full.AsSpan(Path.GetPathRoot(full)!.Length).Contains(':'))
            throw new ArgumentException();
        return full;
    }
}
