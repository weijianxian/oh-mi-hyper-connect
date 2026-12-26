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
    private int _duplicates;
    private int _skipped;
    private bool _hasFolder;

    internal IReadOnlyList<FileItem> Files => _files;
    internal bool NeedsPreview => _hasFolder || _skipped != 0 || _duplicates != 0 || HasSameName(_files);
    internal string Skipped => (_duplicates, _skipped) switch
    {
        (0, 0) => "",
        (_, 0) => $"已跳过 {_duplicates} 个重复项。",
        (0, _) => $"已跳过 {_skipped} 个链接、隐藏、系统或无法读取的项目。",
        _ => $"已跳过 {_duplicates} 个重复项和 {_skipped} 个链接、隐藏、系统或无法读取的项目。"
    };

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
        Action<FileItem>? remove, CancellationToken token)
    {
        var selection = new FileSelection();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<(uint Volume, ulong Index)>();
        var total = 0L;
        foreach (var file in queued)
        {
            seen.Add(file.Path);
            if (file.Source is { Index: not 0 } stamp) identities.Add((stamp.Volume, stamp.Index));
            total = checked(total + file.Size);
        }
        var inspected = 0;
        var rootDepth = 0;
        using var sources = new FileSendSources();
        foreach (var path in paths)
        {
            Visit(path, 0);
        }
        token.ThrowIfCancellationRequested();
        if (selection._files.Count == 0)
        {
            if (selection._skipped != 0)
                throw new FileSelectionException("没有可发送的文件。请检查文件权限，选择可读取的普通文件或文件夹。");
            if (selection._duplicates != 0) throw new FileSelectionException("所选文件已在待发送列表中。");
            throw new FileSelectionException("没有可发送的文件，空文件夹会被跳过。");
        }
        return selection;

        void Visit(string path, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++inspected > MaxEntries) throw TooManyEntries();
            try
            {
                var fullPath = depth == 0 ? Normalize(path) : path;
                if (depth == 0)
                {
                    var root = Path.GetPathRoot(fullPath)!;
                    rootDepth = fullPath == root ? 0 : 1 + fullPath.AsSpan(root.Length).Count('\\');
                }
                if (rootDepth + depth > MaxDepth) throw TooDeep();
                if (seen.Contains(fullPath))
                {
                    selection._duplicates++;
                    return;
                }
                if (depth == 0) sources.HoldParents(fullPath, token);
                var attributes = File.GetAttributes(fullPath);
                if (fullPath[^1] is ' ' or '.' ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    (depth != 0 && (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0))
                {
                    selection._skipped++;
                    return;
                }
                seen.Add(fullPath);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    selection._hasFolder = true;
                    sources.HoldDirectory(fullPath);
                    var first = selection._files.Count;
                    foreach (var child in Directory.EnumerateFileSystemEntries(fullPath))
                    {
                        Visit(child, depth + 1);
                    }
                    if (depth == 0)
                        selection._files.Sort(first, selection._files.Count - first, ByPath);
                    return;
                }

                var source = sources.HoldFile(fullPath);
                if (source.Index != 0 && !identities.Add((source.Volume, source.Index)))
                {
                    selection._duplicates++;
                    return;
                }
                if (queued.Count + selection._files.Count >= MaxFiles)
                    throw new FileSelectionException($"每批最多发送 {MaxFiles} 个文件，本次未添加，请分批选择。");
                if (source.Length > long.MaxValue - total)
                    throw new FileSelectionException("文件总大小超出范围，请分批选择。");
                total += source.Length;
                var file = new TransferFile(Path.GetFileName(fullPath), source.Length);
                selection._files.Add(new FileItem(file, fullPath, remove) { Source = source, FromFolder = depth > 0 });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                selection._skipped++;
            }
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
