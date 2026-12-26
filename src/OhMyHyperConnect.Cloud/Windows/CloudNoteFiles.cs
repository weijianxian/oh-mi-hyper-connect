using System.Text;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

/// <summary>保存用户选择导出的 Markdown 文件或带图片的单篇目录。</summary>
public static partial class CloudNoteFiles
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static Task<string> SaveAsync(string folder, CloudServiceItem item, string markdown, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // 本地副本只作写入参数。获取正文时必须传递列表中的原始对象。
        var file = item with { Name = FileName(item.Name), Size = Utf8.GetByteCount(markdown) };
        return CloudMediaFiles.SaveAsync(folder, file,
            (stream, cancellationToken) => WriteMarkdownAsync(stream, markdown, cancellationToken), token);
    }

    private static async Task WriteMarkdownAsync(Stream stream, string markdown, CancellationToken token)
    {
        await using var writer = new StreamWriter(stream, Utf8, 16384, leaveOpen: true);
        await writer.WriteAsync(markdown.AsMemory(), token).ConfigureAwait(false);
        await writer.FlushAsync(token).ConfigureAwait(false);
    }

    private static string FileName(string title)
    {
        var stem = new StringBuilder();
        foreach (var value in title)
        {
            if (stem.Length >= 160 && !char.IsLowSurrogate(value)) break;
            var invalid = char.IsControl(value) || "<>:\"/\\|?*".Contains(value) ||
                value is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069';
            stem.Append(invalid ? '_' : value);
        }
        var name = stem.ToString().Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) name = "无标题笔记";
        return CloudEntry.IsValidName(name + ".md") ? name + ".md" : "_" + name + ".md";
    }
}
