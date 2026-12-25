using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Devices;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;

namespace OhMyHyperConnect.Devices;

internal sealed class ScreenPlayer : IDisposable
{
    private readonly MediaPlayerElement _element;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action _onFailed;
    private readonly Lock _gate = new();
    private MpegTsDemuxer? _demuxer;
    private readonly Action<int, int> _onPlaying;
    private Playback? _current;
    private Playback? _attached; // 只在 UI 线程访问
    private bool _receivedMedia;

    public ScreenPlayer(MediaPlayerElement element, Action<int, int> onPlaying, Action onFailed)
    {
        _element = element;
        _dispatcher = element.DispatcherQueue;
        _onPlaying = onPlaying;
        _onFailed = onFailed;
        _demuxer = new MpegTsDemuxer(QueueFrame);
    }

    public string FirstFrameTimeoutMessage
    {
        get
        {
            lock (_gate)
            {
                if (_current != null) return "已收到视频帧，但 Windows 未能显示画面，请检查 H.264 解码支持。";
                return _receivedMedia
                    ? "已收到投屏数据，但缺少可解码的关键帧，请重新投屏。"
                    : "等待手机画面超时，请检查设备连接后重试。";
            }
        }
    }

    public void Push(ReadOnlyMemory<byte> transportStream)
    {
        Playback next;
        lock (_gate)
        {
            if (_demuxer == null)
                return;
            _receivedMedia = true;
            var previous = _current;
            _demuxer.Push(transportStream.Span);
            if (_current == null || _current == previous)
                return;
            next = _current;
        }
        if (!_dispatcher.TryEnqueue(Attach))
            Fail(next);
    }

    private void QueueFrame(H264Frame frame)
    {
        // 旋转后由新尺寸的 IDR 开始独立的媒体源，避免混用两个解码器的帧。
        if (_current == null || !_current.Matches(frame))
        {
            _current?.Complete();
            _current = new Playback(this, frame.Width, frame.Height);
        }
        _current.Write(frame);
    }

    private void Attach()
    {
        Playback? next;
        lock (_gate)
            next = _current;
        if (next == null || next == _attached)
            return;
        try
        {
            Detach();
            _attached = next;
            next.Start();
        }
        catch (Exception)
        {
            Fail(next);
        }
    }

    private void Played(Playback playback, int width, int height)
    {
        _dispatcher.TryEnqueue(() =>
        {
            lock (_gate)
            {
                if (playback != _current) return;
            }
            _onPlaying(width, height);
        });
    }

    private void Fail(Playback playback)
    {
        lock (_gate)
        {
            if (playback != _current)
                return;
            Stop();
        }
        _dispatcher.TryEnqueue(() =>
        {
            Detach();
            _onFailed();
        });
    }

    private void Stop()
    {
        _demuxer = null;
        _current?.Complete();
        _current = null;
    }

    private void Detach()
    {
        var previous = _attached;
        _attached = null;
        try
        {
            previous?.Dispose();
        }
        catch (Exception error) when (error is ObjectDisposedException or COMException)
        {
            // 窗口关闭或解码失败时，系统可能已关闭媒体对象。
        }
    }

    public void Dispose()
    {
        lock (_gate)
            Stop();
        Detach();
    }

    private sealed class Playback(ScreenPlayer owner, int width, int height) : IDisposable
    {
        private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);
        private readonly Channel<H264Frame> _frames = Channel.CreateBounded<H264Frame>(6);
        private readonly SemaphoreSlim _sampleGate = new(1, 1);
        private bool _waitingForKeyFrame;
        private int _rendered;
        private TimeSpan? _origin;
        private MediaStreamSource? _stream;
        private MediaSource? _source;
        private MediaPlayer? _player;

        public bool Matches(H264Frame frame) => frame.Width == width && frame.Height == height;

        public void Write(H264Frame frame)
        {
            if (!_waitingForKeyFrame && _frames.Writer.TryWrite(frame))
                return;

            // 解码跟不上时保留已排队的连续帧，等下一个 IDR 再跳到直播位置。
            _waitingForKeyFrame = !frame.IsKeyFrame;
            if (_waitingForKeyFrame)
                return;
            Drain();
            _frames.Writer.TryWrite(frame with { Discontinuous = true });
        }

        public void Complete()
        {
            _frames.Writer.TryComplete();
            Drain();
        }

        private void Drain()
        {
            while (_frames.Reader.TryRead(out _)) { }
        }

        public void Start()
        {
            var video = VideoEncodingProperties.CreateH264();
            video.Width = (uint)width;
            video.Height = (uint)height;
            video.FrameRate.Numerator = 30;
            video.FrameRate.Denominator = 1;
            _stream = new MediaStreamSource(new VideoStreamDescriptor(video))
            {
                IsLive = true,
                CanSeek = false,
                BufferTime = TimeSpan.Zero
            };
            _stream.Starting += static (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
            _stream.SampleRequested += SampleRequested;
            _stream.SampleRendered += SampleRendered;
            _stream.Closed += Closed;
            _source = MediaSource.CreateFromMediaStreamSource(_stream);
            _player = new MediaPlayer { RealTimePlayback = true };
            _player.MediaFailed += MediaFailed;
            owner._element.SetMediaPlayer(_player);
            owner._element.Source = _source;
            _player.Play();
        }

        private void SampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
            _ = SupplySampleAsync(args.Request);
        }

        private async Task SupplySampleAsync(MediaStreamSourceSampleRequest request)
        {
            bool entered = false;
            try
            {
                var deferral = request.GetDeferral();
                try
                {
                    // 预取请求可能重叠，首个 IDR 和后续预测帧必须按出队顺序交付。
                    while (!await _sampleGate.WaitAsync(ProgressInterval).ConfigureAwait(false))
                        request.ReportSampleProgress(0);
                    entered = true;
                    var frame = await ReadFrameAsync(request).ConfigureAwait(false);
                    _origin ??= frame.Timestamp;
                    var sample = MediaStreamSample.CreateFromBuffer(frame.Data.AsBuffer(), frame.Timestamp - _origin.Value);
                    sample.Duration = frame.Duration;
                    sample.KeyFrame = frame.IsKeyFrame;
                    sample.Discontinuous = frame.Discontinuous;
                    request.Sample = sample;
                }
                finally
                {
                    deferral.Complete();
                }
            }
            catch (ChannelClosedException)
            {
                // 停止或切换尺寸时，以空样本结束尚未完成的请求。
            }
            catch (Exception)
            {
                owner.Fail(this);
            }
            finally
            {
                if (entered) _sampleGate.Release();
            }
        }

        private async ValueTask<H264Frame> ReadFrameAsync(MediaStreamSourceSampleRequest request)
        {
            if (_frames.Reader.TryRead(out var frame))
                return frame;

            // 等待恢复关键帧时，持续向媒体管线报告进度。每次超时仍等待同一次读取。
            var pending = _frames.Reader.ReadAsync().AsTask();
            while (true)
            {
                try
                {
                    return await pending.WaitAsync(ProgressInterval).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    request.ReportSampleProgress(0);
                }
            }
        }

        private void SampleRendered(MediaStreamSource sender, MediaStreamSourceSampleRenderedEventArgs args)
        {
            if (Interlocked.Exchange(ref _rendered, 1) == 0)
                owner.Played(this, width, height);
        }

        private void Closed(MediaStreamSource sender, MediaStreamSourceClosedEventArgs args) =>
            owner.Fail(this);

        private void MediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) =>
            owner.Fail(this);

        public void Dispose()
        {
            using var player = _player;
            using var source = _source;
            if (_stream != null)
            {
                _stream.SampleRequested -= SampleRequested;
                _stream.SampleRendered -= SampleRendered;
                _stream.Closed -= Closed;
            }
            if (player == null)
                return;
            player.MediaFailed -= MediaFailed;
            if (owner._element.MediaPlayer != player)
                return;
            try
            {
                if (player.PlaybackSession.CanPause)
                    player.Pause();
            }
            finally
            {
                owner._element.Source = null;
                owner._element.SetMediaPlayer(null);
            }
        }
    }
}
