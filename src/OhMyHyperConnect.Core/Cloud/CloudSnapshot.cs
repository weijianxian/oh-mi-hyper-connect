using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace OhMyHyperConnect.Core.Cloud;

/// <summary>已完成分页的云盘快照。受保护的内容不可用时，缺席的项目不能视为云端已删除。</summary>
public sealed record CloudSnapshot(IReadOnlyList<CloudEntry> Entries, int ProtectedCount = 0)
{
    private const int MaxPathLength = 32767;

    internal static string RootPath(string folder, string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (folder.Length < 3 || !char.IsAsciiLetter(folder[0]) || folder[1] != ':' ||
            folder[2] is not ('\\' or '/') || folder[3..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
                .Any(part => !CloudEntry.IsValidName(part)))
            throw new ArgumentException("请选择有效的本地绝对路径。", nameof(folder));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(accountId));
        var root = Path.Join(Path.GetFullPath(folder), $"小米云盘-{Convert.ToHexStringLower(hash.AsSpan(0, 8))}");
        if (root.Length >= MaxPathLength) throw new PathTooLongException("云盘目录路径过长。");
        return root;
    }

    internal static async Task<CloudSnapshot> ReadAsync(
        ICloudDrive drive, string rootPath, CancellationToken cancellationToken)
    {
        var entries = new List<CloudEntry>();
        var pending = new Queue<CloudEntry?>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var protectedCount = 0;
        pending.Enqueue(null);
        while (pending.TryDequeue(out var parent))
        {
            cancellationToken.ThrowIfCancellationRequested();
            CloudDirectoryListing listing;
            try
            {
                listing = await ListAsync(drive, parent?.Item.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (CloudItemAccessException) when (parent != null)
            {
                // 某些子目录只有打开时才报告受保护。整层略过，避免显示成一个空文件夹。
                protectedCount++;
                continue;
            }

            if (parent != null) entries.Add(parent);
            protectedCount = checked(protectedCount + listing.ProtectedCount);
            var items = listing.Items;
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(item.Id) || !visited.Add(item.Id) || item.Size < 0)
                    throw new InvalidDataException("云盘条目标识重复、目录循环或条目信息无效。");
                if (!CloudEntry.IsValidName(item.Name))
                    throw new InvalidDataException("云盘中有 Windows 不支持的文件名，请在云端重命名后重试。");
                reserved.Add(item.Name);
            }

            // 先保留原名，再按稳定标识分配重名后缀。云端返回顺序变化时仍使用同一路径。
            var copies = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items.OrderBy(item => item.Id, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = item.Name;
                if (!copies.TryAdd(name, 0))
                {
                    var index = copies[name];
                    do
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        name = CopyName(item.Name, ++index);
                    } while (!reserved.Add(name));
                    copies[item.Name] = index;
                }

                var path = Path.Join(parent?.RelativePath, name);
                if (rootPath.Length + 1 + path.Length >= MaxPathLength)
                    throw new PathTooLongException("云盘中的文件路径过长。");
                var entry = new CloudEntry(path, item);
                if (item.IsFolder) pending.Enqueue(entry);
                else entries.Add(entry);
            }
        }
        return new CloudSnapshot(entries, protectedCount);
    }

    private static async Task<CloudDirectoryListing> ListAsync(
        ICloudDrive drive, string? parentId, CancellationToken cancellationToken)
    {
        // 仅重试幂等的单层列表读取，避免重新提交已写入部分内容的下载或快照。
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await drive.ListAsync(parentId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (attempt < 2 && error is IOException or TimeoutException or
                HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError })
            {
                await Task.Delay(250 << attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string CopyName(string name, int index)
    {
        var suffix = $" ({index})";
        var extension = Path.GetExtension(name);
        if (extension.Length == name.Length || extension.Length + suffix.Length >= CloudEntry.MaxNameLength)
            extension = "";
        var length = Math.Min(name.Length - extension.Length, CloudEntry.MaxNameLength - extension.Length - suffix.Length);
        if (char.IsHighSurrogate(name[length - 1])) length--;
        return name[..length] + suffix + extension;
    }
}
