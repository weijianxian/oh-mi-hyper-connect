using System.Text.Json;
using OhMyHyperConnect.Core.Devices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>DistributedFileServer 单次分类清单。只接受加密的 JSON 清单，不缓存手机数据库。</summary>
internal sealed class XiaomiRemoteFileIndex(XiaomiKcpLink link, byte[] key)
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private const int MaxBlock = 64_592;
    private readonly XiaomiLyraMedia.Reader _reader = new();

    internal async Task AssociateAsync(uint sdkId, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await link.SendAsync(XiaomiLyraMedia.Association(sdkId), timeout.Token);
        var reply = await ReceiveAsync(timeout.Token) ?? throw new InvalidDataException();
        if (reply.Kind is not (0 or 4) || reply.Id != sdkId) throw new InvalidDataException();
    }

    private async Task<XiaomiSdkPacket?> ReceiveAsync(CancellationToken token, bool allowLegacyEnd = false)
    {
        while (true)
        {
            var frame = await link.ReceiveAsync(token);
            var packet = _reader.Read(key, frame, allowLegacyEnd, out bool legacyEnd);
            if (legacyEnd) return null;
            if (packet is not null) return packet;
        }
    }

    internal async Task<RemoteFileListing> ReadAsync(string request, CancellationToken token)
    {
        var header = await ReceiveAsync(token) ?? throw new InvalidDataException();
        // 旧服务在同一条独占数据通道上直接发送 JSON 数组。
        if (header.Kind == 1 && header.Values.Count == 1 && header.Values.TryGetValue(0, out var json))
            return Parse(json, token);

        int? expected = ReadHeader(header, request);
        await SendStateAsync(header.Id, 2, token);
        using var content = new MemoryStream(Math.Min(expected ?? MaxBlock, MaxBlock));
        int empty = 0;
        bool shortBlock = false;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            // 旧版未知长度流可能在短尾块后静默结束。仍需解析出完整且唯一的 JSON 数组。
            if (content.Length > 0) idle.CancelAfter(shortBlock ? 800 : 3000);
            XiaomiSdkPacket? received;
            try { received = await ReceiveAsync(idle.Token, content.Length > 0); }
            catch (OperationCanceledException) when (shortBlock && !token.IsCancellationRequested &&
                idle.IsCancellationRequested) { break; }
            if (received is null) break;
            var block = received;
            if (UInt32(block, 0) != header.Id) throw new InvalidDataException();
            if (block.Kind == 2 && block.Values.Count == 3 && UInt32(block, 1) == 3 &&
                block.Values.TryGetValue(2, out var item) && item is [0xff, 0xff]) break;
            if (block.Kind != 3 || !block.Values.TryGetValue(1, out var position) || position.Length != 8 ||
                ReadUInt64BigEndian(position) != (ulong)content.Length) throw new InvalidDataException();
            uint size = UInt32(block, 2);
            if (size == uint.MaxValue && (!block.Values.TryGetValue(3, out var end) || end.Length == 0)) break;
            if (block.Values.Count != 4 || !block.Values.TryGetValue(3, out var data) ||
                data.Length != size || data.Length > MaxBlock) throw new InvalidDataException();
            if (data.Length == 0)
            {
                if (content.Length > 0) break;
                if (++empty > 4) throw new InvalidDataException();
                continue;
            }
            if (content.Length + size > (expected ?? MaxBytes))
                throw new RemoteFileException("分类清单过大或长度不符，请按文件夹浏览。");
            content.Write(data);
            shortBlock = expected == null && size < MaxBlock;
            if (content.Length == expected)
            {
                // 新服务会在数据后发送同一 packet id 的 state=3；短暂排空终态再回确认，
                // 避免手机的发送端把提前到达的确认当成普通控制帧丢弃。
                using var completion = CancellationTokenSource.CreateLinkedTokenSource(token);
                completion.CancelAfter(TimeSpan.FromMilliseconds(250));
                try { await ReceiveAsync(completion.Token, allowLegacyEnd: true); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested &&
                    completion.IsCancellationRequested) { }
                catch (InvalidDataException) { }
                break;
            }
        }
        if (expected.HasValue && content.Length != expected.Value) throw new InvalidDataException();
        var result = Parse(content.GetBuffer().AsSpan(0, (int)content.Length), token);
        await SendStateAsync(header.Id, 3, token);
        return result;
    }

    private static uint UInt32(XiaomiSdkPacket packet, ushort field) =>
        packet.Values.TryGetValue(field, out var value) && value.Length == 4
            ? ReadUInt32BigEndian(value) : throw new InvalidDataException();

    private static int? ReadHeader(XiaomiSdkPacket packet, string request)
    {
        if (packet.Kind != 2 || packet.Values.Count != 3 || UInt32(packet, 0) != packet.Id ||
            UInt32(packet, 1) != 1 || !packet.Values.TryGetValue(2, out var payload) || payload.Length is < 50 or > 2353)
            throw new InvalidDataException();
        // FromFile 的第 2 项是 choice 0，内容为长度、类型、文件名和业务标签四个子节点。
        ReadOnlySpan<byte> fields = payload;
        if (ReadUInt16BigEndian(fields) != 0 || ReadUInt32BigEndian(fields[2..]) != 0x01000000 ||
            ReadUInt32BigEndian(fields[6..]) != fields.Length - 10) throw new InvalidDataException();
        fields = fields[10..];
        var length = Take(ref fields, 4, 0, 8);
        if (length.Length != 8) throw new InvalidDataException();
        ulong size = ReadUInt64BigEndian(length);
        var type = Take(ref fields, 5, 1, 255);
        _ = Take(ref fields, 5, 2, 1024);
        var tag = Take(ref fields, 5, 3, 1024);
        if (!fields.IsEmpty) throw new InvalidDataException();

        using var doc = JsonDocument.Parse((tag.IsEmpty ? type : tag).ToArray());
        var info = doc.RootElement;
        if (info.ValueKind != JsonValueKind.Object || !info.TryGetProperty("file_type", out var kind) ||
            kind.ValueKind != JsonValueKind.String || kind.GetString() != "android_type_DB" ||
            info.TryGetProperty("random_id", out var id) && (id.ValueKind != JsonValueKind.String || id.GetString() != request))
            throw new InvalidDataException();
        if (size is 0 or ulong.MaxValue) return null;
        if (size > MaxBytes) throw new RemoteFileException("分类清单超过 16 MB，请按文件夹浏览。");
        return (int)size;
    }

    private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> fields, ushort type, ushort key, int maximum)
    {
        if (fields.Length < 8 || ReadUInt16BigEndian(fields) != type || ReadUInt16BigEndian(fields[2..]) != key)
            throw new InvalidDataException();
        uint length = ReadUInt32BigEndian(fields[4..]);
        if (length > maximum || length > fields.Length - 8) throw new InvalidDataException();
        var data = fields.Slice(8, (int)length);
        fields = fields[(8 + (int)length)..];
        return data;
    }

    private Task SendStateAsync(uint packet, uint state, CancellationToken token)
    {
        // SDK 的 State(2) 帧选择整条流 (0xffff)。包号必须回显本次 FromFile 的标识。
        var frame = new byte[52];
        XiaomiLyraMedia.Magic.CopyTo(frame, 0);
        WriteUInt32BigEndian(frame.AsSpan(4), 44);
        WriteUInt16BigEndian(frame.AsSpan(8), 2);
        WriteUInt16BigEndian(frame.AsSpan(10), 0x0100);
        WriteUInt16BigEndian(frame.AsSpan(12), 2);
        WriteUInt32BigEndian(frame.AsSpan(14), 34);
        WriteField(18, 0, packet);
        WriteField(30, 1, state);
        WriteUInt16BigEndian(frame.AsSpan(42), 0x0101);
        WriteUInt16BigEndian(frame.AsSpan(44), 2);
        WriteUInt32BigEndian(frame.AsSpan(46), 2);
        WriteUInt16BigEndian(frame.AsSpan(50), ushort.MaxValue);
        return link.SendAsync(XiaomiLyraMedia.Encrypt(key, frame), token);

        void WriteField(int offset, ushort tag, uint value)
        {
            WriteUInt16BigEndian(frame.AsSpan(offset), 3);
            WriteUInt16BigEndian(frame.AsSpan(offset + 2), tag);
            WriteUInt32BigEndian(frame.AsSpan(offset + 4), 4);
            WriteUInt32BigEndian(frame.AsSpan(offset + 8), value);
        }
    }

    private static RemoteFileListing Parse(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException();
        var rows = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 12 });
        if (!rows.Read() || rows.TokenType != JsonTokenType.StartArray) throw new InvalidDataException();
        var items = new List<RemoteFileEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skipped = 0;
        while (rows.Read() && rows.TokenType != JsonTokenType.EndArray)
        {
            token.ThrowIfCancellationRequested();
            if (skipped + items.Count >= 100_000) throw new RemoteFileException("此分类项目过多，请按文件夹浏览。");
            using var document = JsonDocument.ParseValue(ref rows);
            var entry = ParseEntry(document.RootElement);
            if (entry == null || !seen.Add(entry.RelativePath)) skipped++;
            else items.Add(entry);
        }
        if (rows.TokenType != JsonTokenType.EndArray || rows.Read()) throw new InvalidDataException();
        var sorted = items.OrderByDescending(item => item.Modified).ThenBy(item => item.Name,
            StringComparer.CurrentCultureIgnoreCase).ToArray();
        return new RemoteFileListing(Array.AsReadOnly(sorted), skipped);
    }

    private static RemoteFileEntry? ParseEntry(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("_data", out var name) ||
            name.ValueKind != JsonValueKind.String || name.GetString() is not { Length: > 0 and <= 4120 } path ||
            row.TryGetProperty("is_directory", out var folder) && folder.ValueKind != JsonValueKind.False ||
            !row.TryGetProperty("_size", out var length) || length.ValueKind != JsonValueKind.Number ||
            !length.TryGetInt64(out var size) || size < 0) return null;

        const string emulated = "/storage/emulated/0/";
        const string media = "/data/media/0/";
        const string sdcard = "/sdcard/";
        if (path.StartsWith(emulated, StringComparison.Ordinal)) path = path[emulated.Length..];
        else if (path.StartsWith(media, StringComparison.Ordinal)) path = path[media.Length..];
        else if (path.StartsWith(sdcard, StringComparison.Ordinal)) path = path[sdcard.Length..];
        else if (path.StartsWith("sdcard/", StringComparison.Ordinal)) path = path["sdcard/".Length..];
        else if (path.StartsWith('/')) return null;
        if (!RemoteFilePath.ValidPath(path)) return null;

        DateTimeOffset? modified = null;
        if (row.TryGetProperty("date_modified", out var date) && date.ValueKind == JsonValueKind.Number &&
            date.TryGetInt64(out var raw) && raw > 0)
        {
            try
            {
                modified = raw switch
                {
                    >= 100_000_000_000_000 => DateTimeOffset.FromFileTime(raw),
                    >= 100_000_000_000 => DateTimeOffset.FromUnixTimeMilliseconds(raw),
                    _ => DateTimeOffset.FromUnixTimeSeconds(raw)
                };
            }
            catch (ArgumentOutOfRangeException) { }
        }
        return new RemoteFileEntry(path, false, size, modified);
    }
}
