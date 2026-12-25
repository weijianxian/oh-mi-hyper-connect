// 缓存容量与有效期参考 Aurum807/mi-hyperconnect-lite b3bfcd0 (MIT) 的 features/clipboard/mod.rs。
using Google.Protobuf;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiClipboardCache : IDisposable
{
    private const int Capacity = 3;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly Queue<(byte Sequence, ByteString Text, long Created)> _published = new();
    private readonly Queue<(Advertisement Topic, long Created)> _seen = new();
    private int _sequence = Random.Shared.Next(127);
    private string? _current;
    private long _changed;

    internal XiaomiClipboardCache(TimeProvider clock)
    {
        _clock = clock;
        // 空闲时也释放已过期的文本。查找时单独检查有效期。
        var interval = TimeSpan.FromSeconds(10);
        _timer = clock.CreateTimer(_ => Expire(), null, interval, interval);
    }

    internal byte Publish(ByteString text)
    {
        lock (_gate)
        {
            _sequence = (_sequence + 1) % 127;
            if (_published.Count == Capacity) _published.Dequeue();
            _published.Enqueue(((byte)_sequence, text, _clock.GetTimestamp()));
            return (byte)_sequence;
        }
    }

    internal ByteString? Find(uint sequence)
    {
        lock (_gate)
        {
            foreach (var entry in _published)
                if (entry.Sequence == sequence && _clock.GetElapsedTime(entry.Created) < Lifetime)
                    return entry.Text;
            return null;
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

    internal bool ChangeText(string? text)
    {
        lock (_gate)
        {
            if (text == _current && _clock.GetElapsedTime(_changed) < Lifetime) return false;
            _current = text;
            _changed = _clock.GetTimestamp();
            return true;
        }
    }

    private void Expire()
    {
        lock (_gate)
        {
            while (_published.TryPeek(out var local) && _clock.GetElapsedTime(local.Created) >= Lifetime)
                _published.Dequeue();
            while (_seen.TryPeek(out var remote) && _clock.GetElapsedTime(remote.Created) >= Lifetime)
                _seen.Dequeue();
            if (_clock.GetElapsedTime(_changed) >= Lifetime) _current = null;
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            _published.Clear();
            _seen.Clear();
            _current = null;
        }
    }
}
