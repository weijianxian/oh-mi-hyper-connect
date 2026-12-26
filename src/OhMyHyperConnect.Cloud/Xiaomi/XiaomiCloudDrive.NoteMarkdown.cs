// 独立实现。标题层级与行内标记的含义参考 micloud-cli 8f7f043（AGPL-3.0-only）。
using System.Text;
using System.Text.Json;

namespace OhMyHyperConnect.Cloud;

public sealed partial class XiaomiCloudDrive
{
    private sealed partial class NoteFormatter
    {
        private enum Block { None, Paragraph, List, Quote, Heading, Divider }

        private Block _block;
        private int _lineStart;
        private Stack<(string Tag, string Closing)>? _styles;

        public static string Markdown(JsonElement entry, string content, string title, CancellationToken token) =>
            AddMarkdownTitle(new NoteFormatter(markdown: true).Format(entry, content, token), title);

        private static string AddMarkdownTitle(string body, string title)
        {
            var heading = new StringBuilder();
            EscapeMarkdown(heading, title.ReplaceLineEndings(" "));
            var name = heading.ToString();
            if (body.Length == 0) return "# " + name + "\n";

            // 无显式标题时列表名称可能来自正文首行，避免在导出时重复这一行。
            var start = body.AsSpan().TrimStart();
            var end = start.IndexOf('\n');
            var first = (end < 0 ? start : start[..end]).TrimEnd();
            var titleLine = first.TrimStart('#').TrimStart().Trim('*');
            if (titleLine.SequenceEqual(name) ||
                (name.Length > 1 && name.EndsWith('…') && titleLine.StartsWith(name.AsSpan(0, name.Length - 1))))
            {
                if (first.Length == 0 || first[0] == '#') return body;
                return body.Insert(body.Length - start.Length, "# ");
            }
            return "# " + name + "\n\n" + body;
        }

        // 仅由已识别的格式标记生成 Markdown。文字中的 HTML、链接、外部图片等按字面保留。
        private static void EscapeMarkdown(StringBuilder output, string text)
        {
            for (var index = 0; index < text.Length; index++)
            {
                char value = text[index];
                switch (value)
                {
                    case '&': output.Append("&amp;"); break;
                    case '<': output.Append("&lt;"); break;
                    case '>': output.Append("&gt;"); break;
                    case '\\' or '*' or '_' or '~' or '#' or '[' or ']' or '|' or '`':
                        output.Append('\\').Append(value);
                        break;
                    case '-' or '+' or '=' when index == 0 || char.IsWhiteSpace(text[index - 1]):
                    case '.' or ')' when index > 0 && char.IsAsciiDigit(text[index - 1]) &&
                        (index + 1 == text.Length || char.IsWhiteSpace(text[index + 1])):
                        output.Append('\\').Append(value);
                        break;
                    default: output.Append(value); break;
                }
            }
        }

        private void BeginMarkdownLine(bool list, bool divider)
        {
            var block = divider ? Block.Divider : _quoteDepth > 0 ? Block.Quote :
                list ? Block.List : Block.Paragraph;
            // 列表、引用和正文之间插入空行，以免后文被当成上一块的续行。
            if (_block != Block.None && (_block != block || divider)) _text.Append('\n');
            _block = block;
            _lineStart = _text.Length;
        }

        private void EndMarkdownLine()
        {
            CloseStyles();
            if (!_lineStarted) _block = Block.None;
            else if (_block is Block.Paragraph or Block.Quote && _text.Length > _lineStart)
                _text.Append("  ");
            _text.Append('\n');
        }

        private void WriteStyle(string name, ReadOnlySpan<char> tag)
        {
            if (name[0] == '/')
            {
                if (_styles != null && _styles.TryPeek(out var style) && name.AsSpan(1).SequenceEqual(style.Tag))
                    _text.Append(_styles.Pop().Closing);
                return;
            }
            if (tag.EndsWith("/>") || _styles?.Count >= 32) return;
            BeginLine();
            var heading = _block == Block.Paragraph && _text.Length == _lineStart;
            var (opening, closing) = name switch
            {
                "size" when heading => ("# ", ""),
                "mid-size" when heading => ("## ", ""),
                "h3-size" when heading => ("### ", ""),
                "i" => ("*", "*"),
                "delete" => ("~~", "~~"),
                "u" => ("<u>", "</u>"),
                "background" => ("<mark>", "</mark>"),
                _ => ("**", "**")
            };
            if (closing.Length == 0) _block = Block.Heading;
            _text.Append(opening);
            _styles ??= new();
            _styles.Push((name, closing));
        }

        private void CloseStyles()
        {
            if (_styles == null) return;
            while (_styles.TryPop(out var style)) _text.Append(style.Closing);
        }
    }
}
