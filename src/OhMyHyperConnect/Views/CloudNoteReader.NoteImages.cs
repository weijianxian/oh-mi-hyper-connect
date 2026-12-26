using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Views;

internal sealed partial class CloudNoteReader
{
    private readonly List<(int Start, Run Run)> _noteRuns = [];

    // 仍用同一个 TextBlock，保留原有的文字、选区和查找下标。Hyperlink 只处理本地点击。
    private void SetNoteBody(TextBlock body, CloudLibraryViewModel.NoteDetail note, string text, int titleEnd)
    {
        int cursor = 0;
        if (_model.ShowNoteImage != null && note.Images is { Count: > 0 } images)
        {
            for (var i = 0; i < images.Count; i++)
            {
                var image = images[i];
                AppendUntil(image.Offset);
                var link = new Hyperlink { Inlines = { MakeRun(CloudNoteImage.Marker) } };
                var label = images.Count == 1 ? "查看图片" : $"查看第 {i + 1} 张图片，共 {images.Count} 张";
                AutomationProperties.SetName(link, label);
                ToolTipService.SetToolTip(link, label);
                link.Click += (_, _) =>
                {
                    if (IsCurrent && !_selecting && body.IsLoaded && ReferenceEquals(body, _body))
                        _model.OpenNoteImage(note, image);
                };
                body.Inlines.Add(link);
            }
        }
        AppendUntil(text.Length);

        void AppendUntil(int end)
        {
            if (cursor < titleEnd && titleEnd < end) body.Inlines.Add(MakeRun(text[cursor..titleEnd]));
            if (cursor < end) body.Inlines.Add(MakeRun(text[cursor..end]));
        }

        Run MakeRun(string value)
        {
            var run = new Run { Text = value };
            if (cursor < titleEnd)
            {
                run.FontSize = 20;
                run.FontWeight = FontWeights.SemiBold;
            }
            _noteRuns.Add((cursor, run));
            cursor += value.Length;
            return run;
        }
    }

    private TextPointer? NotePosition(int position)
    {
        // 元素边界也占 TextPointer 偏移量，始终从匹配文字所在的 Run 内定位。
        for (var i = _noteRuns.Count - 1; i >= 0; i--)
        {
            var (start, run) = _noteRuns[i];
            if (position >= start)
                return run.ContentStart.GetPositionAtOffset(position - start, LogicalDirection.Forward);
        }
        return null;
    }
}
