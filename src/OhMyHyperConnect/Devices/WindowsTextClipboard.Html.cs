using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using OhMyHyperConnect.Core.Devices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Html;

namespace OhMyHyperConnect.Devices;

internal sealed partial class WindowsTextClipboard
{
    private static string? ReadHtml(nint pointer, nuint size)
    {
        // CF_HTML 另有以 UTF-8 字节为单位的偏移头。只向对端发送选中片段。
        if (size == 0 || size > (nuint)(MaxTextBytes + 4096)) return null;
        var bytes = new byte[(int)size];
        Marshal.Copy(pointer, bytes, 0, bytes.Length);
        var end = Array.IndexOf(bytes, (byte)0);
        try
        {
            var formatted = Utf8.GetString(bytes, 0, end < 0 ? bytes.Length : end);
            return formatted.StartsWith("Version:", StringComparison.OrdinalIgnoreCase) ? formatted : null;
        }
        catch (DecoderFallbackException) { return null; }
    }

    // 静态富文本仅保留文字排版。带外部资源或内嵌图片的片段回退到文本，图片走单独授权的通道。
    private static readonly Regex Resources = new(
        @"<\s*(?:img|svg|picture|video|audio|source|link|object|embed|iframe|script|base|meta|form)\b|" +
        @"\b(?:src|background|on[a-z]+)\s*=|url\s*\(|@import\b|\b(?:file|data|javascript|SourceURL):",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static string? StaticHtml(string html)
    {
        try
        {
            var formatted = html.StartsWith("Version:", StringComparison.OrdinalIgnoreCase)
                ? html : HtmlFormatHelper.CreateHtmlFormat(html);
            var fragment = HtmlFormatHelper.GetStaticFragment(formatted);
            return IsValidText(fragment) && !Resources.IsMatch(fragment) ? fragment : null;
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static (string? Text, string? Html) FormatText(ClipboardContent content)
    {
        var text = content.Text;
        var fragment = content.Html != null && IsValidText(content.Html) ? StaticHtml(content.Html) : null;
        if (fragment == null) return (text, null);
        try
        {
            if (text == null)
            {
                var fallback = HtmlUtilities.ConvertToText(fragment);
                if (IsValidText(fallback)) text = fallback;
            }
            return (text, HtmlFormatHelper.CreateHtmlFormat(fragment));
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException)
        {
            return (text, null);
        }
    }
}
