using System.Globalization;
using System.Text;

namespace OhMyHyperConnect.Core.Transfers;

public sealed record LocalDeviceName(string DefaultName, string? CustomName = null, bool ReadFailed = false)
{
    // 与 Lyra 发现信息中设备名的 UTF-8 字节上限一致。
    public const int MaxUtf8Bytes = 64;

    public string DisplayName => CustomName ?? DefaultName;

    public static string? ValidationError(string value)
    {
        var name = value.AsSpan().Trim();
        if (name.IsEmpty) return "请输入本机名称。";
        if (name.Length > MaxUtf8Bytes || Encoding.UTF8.GetByteCount(name) > MaxUtf8Bytes)
            return $"本机名称最多 {MaxUtf8Bytes} 个 UTF-8 字节，请缩短名称。";
        // 查找手机的响铃请求用斜杠分隔账号、设备名和时间戳。
        if (name.Contains('/')) return "本机名称不能含有斜杠 /。";

        // 在原始输入上检查，避免首尾的控制字符被 Trim 忽略。
        for (var index = 0; index < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, index, out var rune)) return "本机名称中有无效字符。";
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return "本机名称不能含有控制字符、格式字符或换行符。";
            index += rune.Utf16SequenceLength;
        }
        return null;
    }
}

public interface IDeviceNameStore
{
    /// <summary>当前 Windows 用户的本机显示名，独立于小米账号和设备身份。</summary>
    Task<LocalDeviceName> LoadDeviceNameAsync(CancellationToken cancellationToken);

    /// <summary>传入 null 恢复系统默认名称。成功后返回新连接使用的名称。</summary>
    Task<LocalDeviceName> SaveDeviceNameAsync(string? name, CancellationToken cancellationToken);
}
