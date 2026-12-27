namespace OhMyHyperConnect.Cloud;

// 票据和记录的二进制字段可使用标准或 URL 字母表。只在调用方持有的临时缓冲区中转换。
internal static class XiaomiCloudBase64
{
    internal static ReadOnlySpan<char> Normalize(Span<char> text)
    {
        if (text.EndsWith("\r\n")) text = text[..^2];
        else if (text.EndsWith("\n")) text = text[..^1];
        if (text.IsEmpty || text.ContainsAny(" \r\n\t%")) return [];
        if (text.ContainsAny('+', '/'))
        {
            if (text.ContainsAny('-', '_')) return [];
            text.Replace('+', '-');
            text.Replace('/', '_');
        }
        return text;
    }
}
