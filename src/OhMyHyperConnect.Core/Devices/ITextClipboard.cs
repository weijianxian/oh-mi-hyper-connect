namespace OhMyHyperConnect.Core.Devices;

public interface ITextClipboard
{
    const int MaxTextBytes = 60 * 1024;

    /// <summary>只报告订阅后由本机新复制的文本。远端写入不触发该事件。</summary>
    event Action<string>? TextCopied;

    Task SetTextAsync(string text, CancellationToken cancellationToken);
}
