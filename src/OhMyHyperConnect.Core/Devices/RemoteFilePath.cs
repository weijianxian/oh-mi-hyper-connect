using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Core.Devices;

/// <summary>手机共享内使用正斜杠分隔的相对路径。根目录仅由授权列表下标表示。</summary>
public static class RemoteFilePath
{
    // 沿用本项目的 Windows 文件名规则，额外排除手机上的隐藏路径段。
    public static bool ValidName(string name) =>
        CloudEntry.IsValidName(name) && name[0] != '.';

    public static bool ValidRoot(string name) => ValidName(name) && !name.EndsWith('$');

    public static bool ValidPath(string path) =>
        path.Length is > 0 and <= 4096 && path.Split('/', 129) is { Length: <= 128 } parts &&
        parts.All(ValidName);

    internal static bool IsDirectChild(RemoteFileEntry? folder, RemoteFileEntry entry)
    {
        // 上级目录来自已校验的原条目。逐段进入时只需校验新增的单段及完整父路径。
        string path = entry.RelativePath;
        if (path.Length > 4096 || !ValidName(entry.Name)) return false;
        int separator = path.LastIndexOf('/');
        if (folder == null) return separator == -1;
        return separator == folder.RelativePath.Length && path.StartsWith(folder.RelativePath, StringComparison.Ordinal)
            && path.AsSpan().Count('/') < 128;
    }
}
