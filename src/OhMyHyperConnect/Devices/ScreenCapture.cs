using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Playback;

namespace OhMyHyperConnect.Devices;

internal static class ScreenCapture
{
    // 一次取帧需要 GPU 和 CPU 两份 BGRA 位图，各自最多 64 MiB。
    internal static bool SupportsSize(int width, int height) =>
        width > 0 && height > 0 && (long)width * height <= 16 * 1024 * 1024;

    internal static async Task<SoftwareBitmap> CopyAsync(MediaPlayer player, int width, int height,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SupportsSize(width, height)) throw new NotSupportedException();

        using var frame = VideoFrame.CreateAsDirect3D11SurfaceBacked(
            DirectXPixelFormat.B8G8R8A8UIntNormalized, width, height);
        var copied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new Lock();
        bool finished = false;
        void CopyFrame(MediaPlayer sender, object args)
        {
            lock (gate)
            {
                if (finished) return;
                finished = true;
                try
                {
                    sender.CopyFrameToVideoSurface(frame.Direct3DSurface);
                    copied.TrySetResult();
                }
                catch (Exception error)
                {
                    copied.TrySetException(error);
                }
            }
        }

        // 仅在用户请求时切换到帧服务器，复制下一帧手机视频后立即恢复窗口渲染。
        player.VideoFrameAvailable += CopyFrame;
        try
        {
            player.IsVideoFrameServerEnabled = true;
            await copied.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
        }
        finally
        {
            // 取消可能与解码回调并发。先等当前复制退出，再释放目标表面。
            lock (gate) finished = true;
            try { player.IsVideoFrameServerEnabled = false; }
            finally { player.VideoFrameAvailable -= CopyFrame; }
        }
        token.ThrowIfCancellationRequested();
        return await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Direct3DSurface, BitmapAlphaMode.Ignore)
            .AsTask(token);
    }

    internal static async Task SaveAsync(SoftwareBitmap bitmap, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory) ||
            !string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();

        // 仅沿用选择器中已经确认的覆盖，编码期间新出现的同名文件保留。
        var replace = File.Exists(path);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            64 * 1024, FileOptions.Asynchronous);
        try
        {
            await using (output)
            using (var stream = output.AsRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(token);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync().AsTask(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: replace);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
