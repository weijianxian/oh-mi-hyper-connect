using System.Diagnostics.Tracing;
using System.Text;
using System.Threading.Channels;

namespace OhMyHyperConnect.Diagnostics;

internal sealed class ProtocolTraceListener : EventListener
{
    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name is "OhMyHyperConnect-Media" or "OhMyHyperConnect-CloudVerification")
            EnableEvents(source, EventLevel.Informational);
    }

    protected override void OnEventWritten(EventWrittenEventArgs data)
    {
        if (data.EventId != 1 || data.Payload is not [string message]) return;
        DiagnosticLog.Info(data.EventSource.Name == "OhMyHyperConnect-Media" ? "Wire" : "CloudVerification", message);
    }
}

internal static class DiagnosticLog
{
    private static readonly Channel<string>? Lines;
    private static readonly Task Worker = Task.CompletedTask;

    static DiagnosticLog()
    {
        try
        {
            if (!ShouldWrite()) return;
            // 协议收包和播放器回调只入队，积压时保留最近的诊断。
            var lines = Channel.CreateBounded<string>(new BoundedChannelOptions(512)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            Lines = lines;
            Worker = Task.Run(() => WriteFileAsync(lines.Reader));
        }
        catch
        {
            // 诊断初始化失败时仍可启动应用。
        }
    }

    internal static bool Enabled => !Worker.IsCompleted;

    internal static void Info(string feature, string message) => Write("INFO", feature, message);

    internal static void Warning(string feature, string message) => Write("WARN", feature, message);

    internal static void Error(string feature, string message) => Write("ERROR", feature, message);

    internal static void Exception(string feature, string context, Exception error) =>
        Write("ERROR", feature, context, error);

    internal static void Shutdown()
    {
        if (Lines?.Writer.TryComplete() == true)
            Worker.Wait(TimeSpan.FromSeconds(1));
    }

    private static bool ShouldWrite()
    {
#if DEBUG
        return true;
#else
        var value = Environment.GetEnvironmentVariable("OMHC_DIAGNOSTIC_LOG");
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
#endif
    }

    private static void Write(string level, string feature, string message, Exception? error = null)
    {
        if (!Enabled || Lines == null) return;
        try
        {
            // 队列只保存固定操作、状态和数值。异常原文、内部异常和堆栈可能包含用户数据。
            if (error != null) message += $" {error.GetType().Name} hr=0x{error.HResult:X8}";
            Lines.Writer.TryWrite($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] [{feature}] {message}");
        }
        catch
        {
            // 全局异常处理也会经过此处。
        }
    }

    private static async Task WriteFileAsync(ChannelReader<string> lines)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("OMHC_LOG_PATH");
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            {
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OhMyHyperConnect", "Logs",
                    $"OhMyHyperConnect-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Environment.ProcessId}.log");
            }
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 8192, FileOptions.SequentialScan);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            while (await lines.WaitToReadAsync().ConfigureAwait(false))
            {
                while (lines.TryRead(out var line)) writer.WriteLine(line);
                writer.Flush();
            }
        }
        catch
        {
            // 目录或磁盘不可用时停止本进程的日志写入。
        }
    }
}
