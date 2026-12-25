// 参考 HyperClix 37d8b46 (MIT) crates/hyperclix-media/src/rtsp.rs。
// Copyright (c) 2026 linglitel，许可见 LICENSE.hyperclix.txt。改用 .NET 流按字节分帧。
using System.Globalization;
using System.Text;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed record WfdRtspMessage(
    string StartLine, uint CSeq, string? Session, string? Transport, string Body);

internal sealed class WfdRtsp(Stream stream)
{
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;
    private readonly byte[] _buffer = new byte[MaxHeaderBytes + 4];
    private int _count;

    internal async Task<WfdRtspMessage?> ReadAsync(CancellationToken token)
    {
        int start = 0;
        int offset;
        while ((offset = _buffer.AsSpan(start, _count - start).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (_count == _buffer.Length)
                throw new InvalidDataException("投屏 RTSP 消息头过长。");

            // 分隔符可能跨两次读取，只需回看上一次末尾的三个字节。
            start = Math.Max(0, _count - 3);
            var read = await stream.ReadAsync(_buffer.AsMemory(_count), token).ConfigureAwait(false);
            if (read == 0)
            {
                if (_count == 0) return null;
                throw new EndOfStreamException("投屏 RTSP 消息头不完整。");
            }
            _count += read;
        }

        var headerLength = start + offset;
        var lines = Encoding.UTF8.GetString(_buffer, 0, headerLength).Split("\r\n");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || line.AsSpan().ContainsAny('\r', '\n', '\0') ||
                !headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim()))
                throw new InvalidDataException("投屏 RTSP 消息头无效。");
        }
        if (!uint.TryParse(headers.GetValueOrDefault("CSeq"), NumberStyles.None,
            CultureInfo.InvariantCulture, out var sequence))
            throw new InvalidDataException("投屏 RTSP 序号无效。");
        var length = 0;
        if (headers.TryGetValue("Content-Length", out var size) &&
            (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out length) ||
             length > MaxBodyBytes))
            throw new InvalidDataException("投屏 RTSP 正文长度无效。");

        var body = new byte[length];
        var bodyStart = headerLength + 4;
        var buffered = Math.Min(_count - bodyStart, length);
        _buffer.AsSpan(bodyStart, buffered).CopyTo(body);
        var consumed = bodyStart + buffered;
        _count -= consumed;
        _buffer.AsSpan(consumed, _count).CopyTo(_buffer);
        if (buffered < length)
            await stream.ReadExactlyAsync(body.AsMemory(buffered), token).ConfigureAwait(false);

        return new WfdRtspMessage(lines[0], sequence, headers.GetValueOrDefault("Session"),
            headers.GetValueOrDefault("Transport"), Encoding.UTF8.GetString(body));
    }

    internal ValueTask WriteAsync(
        string startLine, uint sequence, string? header, string body, CancellationToken token)
    {
        var message = $"{startLine}\r\nCSeq: {sequence}\r\n";
        if (header is not null) message += header + "\r\n";
        if (body.Length != 0) message += "Content-Type: text/parameters\r\n";
        message += $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
        return stream.WriteAsync(Encoding.UTF8.GetBytes(message), token);
    }
}
