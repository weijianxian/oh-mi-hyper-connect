using System.Security.Cryptography;
using Hyperclix.Proto.Features;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class IncomingFile
{
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();
    private readonly byte[]? _digest;

    internal TransferFile FileInfo { get; }

    internal IncomingFile(WireFileInfo file)
    {
        ValidateName(file.Name);
        if (file.Size > long.MaxValue || string.IsNullOrWhiteSpace(file.Id) || file.Id.Length > 1024)
            throw new InvalidDataException("文件大小或标识无效。");
        FileInfo = new TransferFile(file.Name, (long)file.Size);
        var hash = file.Hash.Trim();
        if (hash.Length == 0) return;
        if (hash.Length != SHA256.HashSizeInBytes * 2 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("文件摘要格式错误。");
        _digest = Convert.FromHexString(hash);
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name[^1] is ' ' or '.' ||
            name.IndexOfAny(InvalidNameCharacters) >= 0 || name.Any(char.IsControl) ||
            name.Any(c => c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
            throw new InvalidDataException("文件名包含不支持的字符。");

        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3])))
            throw new InvalidDataException("文件名使用了 Windows 保留名称。");
    }

    internal async Task<string> SaveAsync(
        string directory, int streamId, Func<CancellationToken, ValueTask<XiaomiFileChunk>> read,
        Action<int> progress, Action verifying, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.partial");
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            await using (file)
            {
                await WriteAsync(file, streamId, read, progress, cancellationToken);
                await file.FlushAsync(cancellationToken);
                if (file.Length != FileInfo.Size)
                    throw new InvalidDataException("接收的文件大小与清单不符。");

                verifying();
                if (_digest is not null)
                {
                    file.Position = 0;
                    var actual = await SHA256.HashDataAsync(file, cancellationToken);
                    if (!actual.AsSpan().SequenceEqual(_digest))
                        throw new InvalidDataException("文件内容校验失败。");
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return Publish(temporary, directory, cancellationToken);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private async Task WriteAsync(
        FileStream file, int streamId, Func<CancellationToken, ValueTask<XiaomiFileChunk>> read,
        Action<int> progress, CancellationToken cancellationToken)
    {
        // Lanes are independent. EOF can arrive before data from a slower lane.
        var ranges = new SortedSet<(long Start, long End)>();
        var eof = false;
        long written = 0;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (!eof || written != FileInfo.Size)
        {
            idle.CancelAfter(MiExpressTransfer.IdleTimeout);
            var chunk = await read(idle.Token);
            if (chunk.Id != streamId)
                throw new InvalidDataException("文件分块的传输标识不匹配。");
            if (chunk.Data.Length == 0)
            {
                if (eof || chunk.Offset != FileInfo.Size)
                    throw new InvalidDataException("文件结束位置无效。");
                eof = true;
                continue;
            }
            if (chunk.Offset < 0 || chunk.Offset > FileInfo.Size - chunk.Data.Length)
                throw new InvalidDataException("文件分块超出范围。");

            MergeRange(ranges, chunk.Offset, chunk.Offset + chunk.Data.Length);
            file.Position = chunk.Offset;
            await file.WriteAsync(chunk.Data, idle.Token);
            written += chunk.Data.Length;
            progress(chunk.Data.Length);
        }
    }

    // The sum of disjoint ranges inside [0, size) equals size iff every byte is present.
    private static void MergeRange(SortedSet<(long Start, long End)> ranges, long start, long end)
    {
        var previous = ranges.GetViewBetween((0, 0), (start, long.MaxValue)).Max;
        var next = ranges.GetViewBetween((start, 0), (long.MaxValue, long.MaxValue)).Min;
        if (previous.End > start || (next.End > 0 && end > next.Start))
            throw new InvalidDataException("收到重叠的文件分块。");
        if (previous.End > 0 && previous.End == start)
        {
            ranges.Remove(previous);
            start = previous.Start;
        }
        if (end == next.Start)
        {
            ranges.Remove(next);
            end = next.End;
        }
        ranges.Add((start, end));
    }

    private string Publish(string temporary, string directory, CancellationToken cancellationToken)
    {
        var stem = Path.GetFileNameWithoutExtension(FileInfo.Name);
        var extension = Path.GetExtension(FileInfo.Name);
        for (var copy = 0; ; copy++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var suffix = copy == 0 ? "" : $" ({copy})";
            var maxStem = 255 - suffix.Length - extension.Length;
            if (maxStem <= 0)
            {
                // A leading dot or very long extension can consume the whole name.
                stem = FileInfo.Name;
                extension = "";
                maxStem = 255 - suffix.Length;
            }
            var length = Math.Min(stem.Length, maxStem);
            if (length > 0 && char.IsHighSurrogate(stem[length - 1])) length--;
            var target = Path.Combine(directory, stem[..length] + suffix + extension);
            try
            {
                File.Move(temporary, target, overwrite: false);
                return target;
            }
            catch (IOException) when (File.Exists(target) || Directory.Exists(target))
            {
                // A simultaneous receive can win the same name between attempts.
            }
        }
    }
}
