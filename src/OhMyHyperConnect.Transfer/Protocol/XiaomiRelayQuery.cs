// Mirror CAST 22、30、32 和收件回执 18 的字段语义参照 HyperClix 37d8b46 features/relay.rs。
using System.Globalization;
using System.Text.Unicode;
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>只在一次用户请求内配对前台应用和浏览器消息。唯一的 CAST 读取者按帧顺序交付。</summary>
internal sealed class XiaomiRelayQuery(XiaomiLogical source)
{
    internal const byte Foreground = 22;
    internal const byte AppIntent = 30;
    internal const byte Browser = 32;
    internal const int MaxPayload = 16 * 1024 * 1024;
    private static readonly MessageParser<RelayForeground> AppParser =
        RelayForeground.Parser.WithDiscardUnknownFields(true);
    private static readonly MessageParser<RelayWebPage> PageParser =
        RelayWebPage.Parser.WithDiscardUnknownFields(true);
    private static readonly MessageParser<RelayAppIntent> IntentParser =
        RelayAppIntent.Parser.WithDiscardUnknownFields(true);

    private readonly TaskCompletionSource<(AppRelayPreview Preview, IXiaomiMediaChannel Channel, ulong Session)> _page =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AppRelayPreview? _app;
    private volatile AppRelayPreview? _fallback;
    private bool _browser;

    internal XiaomiLogical Source { get; } = source;
    internal bool Finished => _page.Task.IsCompleted;

    internal void Receive(byte type, byte[] data, IXiaomiMediaChannel channel)
    {
        if (Finished) return;
        try
        {
            if (!ValidFields(data, type)) throw new InvalidDataException();
            if (type == Foreground) UpdateApplication(AppParser.ParseFrom(data));
            else if (type == Browser)
            {
                var page = PageParser.ParseFrom(data);
                ReceivePage(page.Address, page.PackageName, page.SessionId, channel, fromBrowser: true);
            }
            else if (type == AppIntent)
            {
                var intent = IntentParser.ParseFrom(data);
                // 应用可能同时分享内部跳转和普通网页。只接受明确带来源和会话的网页。
                if (intent.SessionId != 0 && !intent.PackageName.IsEmpty)
                    ReceivePage(intent.Address, intent.PackageName, intent.SessionId, channel, fromBrowser: false);
            }
        }
        catch (Exception error) when (error is InvalidProtocolBufferException or InvalidDataException
            or ArgumentException or FormatException)
        {
            // 与参考实现一致：单帧格式错误只丢弃该帧，继续等待本次查询中的后续消息。
        }
    }

    private void UpdateApplication(RelayForeground message)
    {
        if (message.PackageName.IsEmpty) return;
        string package = Package(message.PackageName);
        if (package == "com.miui.home" || message.Hidden || message.Removed)
        {
            if (package == "com.miui.home" || package == _fallback?.PackageName)
            {
                _app = null;
                _fallback = null;
                _browser = false;
            }
            return;
        }

        var name = Label(message.DisplayName, 128);
        _browser = message.Kind == 1;
        _app = new AppRelayPreview(package, name.Length == 0 ? package : name, Label(message.Description, 512));
        _fallback = _app;
    }

    private void ReceivePage(ByteString url, ByteString sourcePackage, ulong sessionId, IXiaomiMediaChannel channel,
        bool fromBrowser)
    {
        var current = _app;
        // 网页省略包名时，只有当前明确的浏览器通告能补足来源。
        if (sourcePackage.IsEmpty && !_browser) return;
        string? package = sourcePackage.IsEmpty ? current?.PackageName : Package(sourcePackage);
        if (package == null || package == "com.miui.home" ||
            (current != null && current.PackageName != package)) return;

        var address = url.Length <= 8192 * 3 && Utf8.IsValid(url.Span) ? url.ToStringUtf8() : "";
        var preview = new AppRelayPreview(package, current?.Name ?? package, current?.Description ?? "", address);
        if (preview.WebAddress == null)
        {
            // 保留浏览器地址被拒的提示，超时才展示。无效地址不能充当前台来源或抢占后续网页。
            if (fromBrowser && !url.IsEmpty) _fallback = preview;
            return;
        }
        _page.TrySetResult((preview, channel, sessionId));
    }

    internal async Task<AppRelayPreview?> WaitAsync(CancellationToken token)
    {
        try
        {
            // 手机主动推送，超时才回退到前台应用或地址被拒的提示。
            (AppRelayPreview Preview, IXiaomiMediaChannel Channel, ulong Session) page;
            try { page = await _page.Task.WaitAsync(TimeSpan.FromSeconds(10), token); }
            catch (TimeoutException) { return _fallback; }
            token.ThrowIfCancellationRequested();
            if (page.Session != 0)
            {
                // 在查询任务上确认收件，避免等待发送时阻塞共享投屏的读包。
                await page.Channel.SendAsync(XiaomiCastProtocol.RelayReceived(page.Session), token);
            }
            return page.Preview;
        }
        finally
        {
            _page.TrySetCanceled();
            _app = null;
            _fallback = null;
        }
    }

    private static string Package(ByteString data)
    {
        if (data.Length > NotificationApps.MaximumLength || !Utf8.IsValid(data.Span))
            throw new InvalidDataException();
        var package = data.ToStringUtf8();
        return NotificationApps.IsPackageName(package) ? package : throw new InvalidDataException();
    }

    private static string Label(ByteString data, int limit)
    {
        if (data.Length > limit * 3 || !Utf8.IsValid(data.Span)) return "";
        string text = data.ToStringUtf8();
        if (text.Length > limit || text.Contains("://", StringComparison.Ordinal)) return "";
        foreach (char c in text)
            if (char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return "";
        return text.Trim();
    }

    // 仅允许每个使用的字段出现一次，拒绝错误的线类型。跳过不同版本的图标、时间及重复目标。
    private static bool ValidFields(byte[] data, byte type)
    {
        using var input = new CodedInputStream(data);
        int seen = 0, count = 0;
        while (!input.IsAtEnd)
        {
            uint tag = input.ReadTag();
            int field = WireFormat.GetTagFieldNumber(tag);
            var wire = WireFormat.GetTagWireType(tag);
            if (++count > 128 || wire is WireFormat.WireType.StartGroup or WireFormat.WireType.EndGroup)
                return false;
            var (bytes, number) = type switch
            {
                Foreground => (field is 1 or 3 or 4, field is 5 or 7 or 12),
                AppIntent => (field is 3 or 5, field == 4),
                _ => (field is 2 or 6, field == 5)
            };
            if (bytes || number)
            {
                if ((seen & (1 << field)) != 0 ||
                    wire != (bytes ? WireFormat.WireType.LengthDelimited : WireFormat.WireType.Varint))
                    return false;
                seen |= 1 << field;
            }
            input.SkipLastField();
        }
        return true;
    }
}
