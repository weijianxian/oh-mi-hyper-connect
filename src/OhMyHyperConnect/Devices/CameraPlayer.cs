using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Devices;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace OhMyHyperConnect.Devices;

// 复用投屏的 MediaStreamSource 生命周期和串行样本交付，每次协商单独计时和排队。
internal sealed class CameraPlayer(CameraSelection selection, MediaPlayerElement element,
    Action<CameraPlayer> rendered, Action<CameraPlayer> failed)
    : ScreenPlayback<CameraFrame>(6, BoundedChannelFullMode.Wait)
{
    private readonly DispatcherQueue _dispatcher = element.DispatcherQueue;
    private bool _waitingForKeyFrame = true;
    private volatile bool _stopped;
    private long _lastRender;
    private TimeSpan? _origin;
    private int _width;
    private int _height;
    private CameraCodec _codec;

    internal CameraSelection Selection { get; } = selection;
    internal (int Width, int Height) Size => (_width, _height);
    internal long LastRendered => Volatile.Read(ref _lastRender);
    internal bool NeedsKeyFrame => !_stopped && _width != 0 && _waitingForKeyFrame;

    internal void Push(CameraFrame frame)
    {
        if (_stopped || _waitingForKeyFrame && !frame.IsKeyFrame) return;
        if (_width == 0)
        {
            _width = frame.Width;
            _height = frame.Height;
            _codec = frame.Codec;
            if (!_dispatcher.TryEnqueue(Attach)) throw new OperationCanceledException();
        }
        if (_width != frame.Width || _height != frame.Height || _codec != frame.Codec)
            throw new CameraUnavailableException("手机改变了相机视频格式，请重新打开预览。");

        if (!_waitingForKeyFrame && Frames.Writer.TryWrite(frame)) return;
        _waitingForKeyFrame = !frame.IsKeyFrame;
        if (_waitingForKeyFrame) return;
        Drain();
        Frames.Writer.TryWrite(frame with { Discontinuous = true });
    }

    private void Attach()
    {
        if (_stopped) return;
        try
        {
            var format = _codec == CameraCodec.Hevc
                ? VideoEncodingProperties.CreateHevc() : VideoEncodingProperties.CreateH264();
            format.Width = (uint)_width;
            format.Height = (uint)_height;
            format.FrameRate.Numerator = 30;
            format.FrameRate.Denominator = 1;
            Start(new VideoStreamDescriptor(format), 0, element);
            if (Player != null) Player.CommandManager.IsEnabled = false;
        }
        catch (Exception error)
        {
            Diagnostics.DiagnosticLog.Warning("Playback", $"Camera start {error.GetType().Name} hr=0x{error.HResult:X8}");
            failed(this);
        }
    }

    protected override MediaStreamSample CreateSample(CameraFrame frame)
    {
        _origin ??= frame.Timestamp;
        var sample = MediaStreamSample.CreateFromBuffer(frame.Data.AsBuffer(), frame.Timestamp - _origin.Value);
        sample.Duration = frame.Duration;
        sample.KeyFrame = frame.IsKeyFrame;
        sample.Discontinuous = frame.Discontinuous;
        return sample;
    }

    protected override void OnFailed() => _dispatcher.TryEnqueue(() => failed(this));

    protected override void OnRendered()
    {
        if (Interlocked.Exchange(ref _lastRender, Environment.TickCount64) == 0)
            _dispatcher.TryEnqueue(() => rendered(this));
    }

    internal void Stop()
    {
        _stopped = true;
        try { Dispose(); }
        catch (Exception error) when (error is ObjectDisposedException or COMException) { }
    }
}
