// 缓存容量与有效期参考 Aurum807/mi-hyperconnect-lite b3bfcd0 (MIT) 的 features/clipboard/mod.rs。
using System.Security.Cryptography;
using Google.Protobuf;
using OhMyHyperConnect.Core.Devices;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiClipboardCache : IDisposable
{
    private const int Capacity = 3;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly List<Entry> _published = new(Capacity);
    private readonly Queue<(ByteString Digest, long Created)> _manualEchoes = new();
    private readonly Queue<(Advertisement Topic, long Created)> _seen = new();
    private int _sequence = Random.Shared.Next(127);
    private (string? Text, string? Html, ByteString? ImageDigest) _current;
    private long _changed;

    internal sealed class Entry(byte sequence, Publication item, long created)
    {
        internal byte Sequence { get; } = sequence;
        internal Publication Item { get; } = item;
        internal long Created { get; } = created;
        internal CancellationTokenRegistration Cancellation { get; set; }
        internal int Replies { get; set; }
    }

    internal XiaomiClipboardCache(TimeProvider clock)
    {
        _clock = clock;
        // 空闲时也释放已过期的内容。查找时单独检查有效期。
        var interval = TimeSpan.FromSeconds(10);
        _timer = clock.CreateTimer(_ => Expire(), null, interval, interval);
    }

    internal byte Publish(ByteString text) => Publish(new Publication(text, null, default));

    internal byte Publish(Publication item)
    {
        lock (_gate)
        {
            item.Manual?.CancellationToken.ThrowIfCancellationRequested();
            _sequence = (_sequence + 1) % 127;
            if (_published.Count == Capacity) Remove(_published[0], ClipboardTextResult.Replaced);
            var entry = new Entry((byte)_sequence, item, _clock.GetTimestamp());
            _published.Add(entry);
            if (item.Manual is { } send)
            {
                // 手动文本不参与自动复制去重。即使通告已撤下，也要拦住手机随后回传的同一段文本。
                if (_manualEchoes.Count == Capacity) _manualEchoes.Dequeue();
                _manualEchoes.Enqueue((Digest(item.Text!), entry.Created));
                entry.Cancellation = send.CancellationToken.Register(() => Withdraw(item, ClipboardTextResult.Cancelled));
            }
            return entry.Sequence;
        }
    }

    internal void Withdraw(Publication item, ClipboardTextResult result)
    {
        lock (_gate)
        {
            // 序号会回绕，同文重发也要区分原始对象。
            if (_published.Find(candidate => ReferenceEquals(candidate.Item, item)) is { } entry) Remove(entry, result);
        }
    }

    private void Remove(Entry entry, ClipboardTextResult result)
    {
        _published.Remove(entry);
        entry.Cancellation.Unregister();
        // 已开始的应答以实际发送结果为准。缓存到期或挤出只阻止新请求。
        if (entry.Replies == 0 || result is ClipboardTextResult.Cancelled or ClipboardTextResult.Disconnected)
            entry.Item.Manual?.Complete(result);
    }

    private static ByteString Digest(ByteString text) => ByteString.CopyFrom(SHA256.HashData(text.Span));

    internal bool IsManualEcho(ClipboardContent content)
    {
        if (content.Text == null) return false;
        lock (_gate)
        {
            if (_manualEchoes.Count == 0 || EncodeText(content.Text) is not { } text) return false;
            var digest = Digest(text);
            return _manualEchoes.Any(entry => entry.Digest.Equals(digest) && _clock.GetElapsedTime(entry.Created) < Lifetime);
        }
    }

    internal ByteString? Find(uint sequence) => FindItem(sequence)?.Text;

    internal Publication? FindItem(uint sequence) => FindEntry(sequence, serveText: false)?.Item;

    internal Entry? FindEntry(uint sequence, bool serveText)
    {
        lock (_gate)
        {
            foreach (var entry in _published)
            {
                if (entry.Sequence != sequence || _clock.GetElapsedTime(entry.Created) >= Lifetime ||
                    entry.Item.Manual?.CancellationToken.IsCancellationRequested == true) continue;
                if (serveText && entry.Item.Manual != null) entry.Replies++;
                return entry;
            }
            return null;
        }
    }

    internal void FinishReply(Entry entry, bool sent)
    {
        lock (_gate)
        {
            var send = entry.Item.Manual!;
            entry.Replies--;
            if (sent) send.Complete(ClipboardTextResult.Supplied);
            else if (entry.Replies == 0)
                Remove(entry, send.CancellationToken.IsCancellationRequested
                    ? ClipboardTextResult.Cancelled : ClipboardTextResult.ReplyFailed);
        }
    }

    internal bool Remember(Advertisement topic)
    {
        lock (_gate)
        {
            if (_seen.Any(entry => entry.Topic == topic && _clock.GetElapsedTime(entry.Created) < Lifetime))
                return false;
            if (_seen.Count == Capacity) _seen.Dequeue();
            _seen.Enqueue((topic, _clock.GetTimestamp()));
            return true;
        }
    }

    internal bool ChangeText(string? text) => ChangeContent(new ClipboardContent(text));

    internal bool ChangeContent(ClipboardContent content)
    {
        var digest = content.Image.IsEmpty ? null : ByteString.CopyFrom(SHA256.HashData(content.Image.Span));
        var next = (content.Text, content.Html, digest);
        lock (_gate)
        {
            if (_current.Equals(next) && _clock.GetElapsedTime(_changed) < Lifetime) return false;
            _current = next;
            _changed = _clock.GetTimestamp();
            return true;
        }
    }

    private void Expire()
    {
        lock (_gate)
        {
            while (_published.Count > 0 && _clock.GetElapsedTime(_published[0].Created) >= Lifetime)
                Remove(_published[0], ClipboardTextResult.Expired);
            while (_manualEchoes.TryPeek(out var echo) && _clock.GetElapsedTime(echo.Created) >= Lifetime)
                _manualEchoes.Dequeue();
            while (_seen.TryPeek(out var remote) && _clock.GetElapsedTime(remote.Created) >= Lifetime)
                _seen.Dequeue();
            if (_clock.GetElapsedTime(_changed) >= Lifetime) _current = default;
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            while (_published.Count > 0) Remove(_published[0], ClipboardTextResult.Disconnected);
            _manualEchoes.Clear();
            _seen.Clear();
            _current = default;
        }
    }
}
