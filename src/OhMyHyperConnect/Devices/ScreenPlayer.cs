using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Diagnostics;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace OhMyHyperConnect.Devices;

internal sealed class ScreenPlayer : IDisposable
{
    private readonly MediaPlayerElement _element;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action _onFailed;
    private readonly Action _onAudioAvailable;
    private readonly Action _onAudioFailed;
    private readonly Lock _gate = new();
    private MpegTsDemuxer? _demuxer;
    private readonly Action<int, int> _onPlaying;
    private Playback? _current;
    private Playback? _attached; // 只在 UI 线程访问
    private AudioPlayback? _audio;
    private CancellationTokenSource? _capture;
    private bool _hasAudio;
    private bool _receivedMedia;
    private long _frameCount;

    public ScreenPlayer(MediaPlayerElement element, Action<int, int> onPlaying, Action onFailed,
        Action onAudioAvailable, Action onAudioFailed)
    {
        _element = element;
        _dispatcher = element.DispatcherQueue;
        _onPlaying = onPlaying;
        _onFailed = onFailed;
        _onAudioAvailable = onAudioAvailable;
        _onAudioFailed = onAudioFailed;
        _demuxer = new MpegTsDemuxer(QueueFrame, QueueAudio);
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

    public bool NeedsKeyFrame()
    {
        lock (_gate)
            return _demuxer?.NeedsKeyFrame == true || _current?.WaitingForKeyFrame == true;
    }

    private void QueueFrame(H264Frame frame)
    {
        _frameCount++;
        if (DiagnosticLog.Enabled && (_frameCount <= 3 || _frameCount % 120 == 0))
            DiagnosticLog.Info("Playback", $"H264 frames={_frameCount} size={frame.Width}x{frame.Height} key={frame.IsKeyFrame} discontinuous={frame.Discontinuous}");
        // 旋转后由新尺寸的 IDR 开始独立的媒体源，避免混用两个解码器的帧。
        if (_current == null || !_current.Matches(frame))
        {
            _current?.Complete();
            _current = new Playback(this, frame.Width, frame.Height);
        }
        _current.Write(frame);
    }

    private void QueueAudio(ReadOnlySpan<byte> frame, bool discontinuous)
    {
        if (!_hasAudio)
        {
            _hasAudio = true;
            _dispatcher.TryEnqueue(() =>
            {
                lock (_gate)
                {
                    if (_demuxer == null) return;
                    // 识别到首个可播放的 AAC 帧后，等用户打开声音再继续组帧。
                    if (_audio == null) _demuxer.SetAudioHandler(null);
                }
                _onAudioAvailable();
            });
        }
        // 默认静音。不创建解码器，也不把静音时收到的音频带到下一次播放。
        _audio?.Write(frame, discontinuous);
    }

    public void SetVolume(double volume)
    {
        if (volume <= 0)
        {
            Mute();
            return;
        }
        AudioPlayback audio;
        lock (_gate)
        {
            if (_demuxer == null || !_hasAudio) return;
            if (_audio == null)
            {
                _demuxer.SetAudioHandler(QueueAudio);
                _audio = new AudioPlayback(this);
            }
            audio = _audio;
        }
        try
        {
            audio.SetVolume(Math.Min(1, volume));
        }
        catch (Exception)
        {
            AudioFailed(audio);
        }
    }

    private void AudioFailed(AudioPlayback failed)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_audio != failed) return;
            Mute();
            _onAudioFailed();
        });
    }

    private void Mute()
    {
        AudioPlayback? audio;
        lock (_gate)
        {
            audio = _audio;
            _audio = null;
            if (audio != null) _demuxer?.SetAudioHandler(null);
        }
        Release(audio);
    }

    public async Task<SoftwareBitmap> CaptureAsync(CancellationToken token)
    {
        var playback = _attached;
        lock (_gate)
        {
            if (playback == null || playback != _current || _capture != null)
                throw new InvalidOperationException();
        }
        using var capture = CancellationTokenSource.CreateLinkedTokenSource(token);
        _capture = capture;
        try
        {
            return await playback.CaptureAsync(capture.Token);
        }
        finally
        {
            _capture = null;
        }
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
        catch (Exception error)
        {
            DiagnosticLog.Warning("Playback", $"H264 start {error.GetType().Name} hr=0x{error.HResult:X8}");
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
            Mute();
            Detach();
            _onFailed();
        });
    }

    private void Stop()
    {
        _demuxer = null;
        _audio?.Complete();
        _current?.Complete();
        _current = null;
    }

    private void Detach()
    {
        _capture?.Cancel();
        var previous = _attached;
        _attached = null;
        Release(previous);
    }

    private static void Release(IDisposable? previous)
    {
        try
        {
            previous?.Dispose();
        }
        catch (Exception error) when (previous is AudioPlayback || error is ObjectDisposedException or COMException)
        {
            // 系统可能已关闭媒体对象。音频输出设备失效时也要继续处理焦点变化和视频。
        }
    }

    public void Dispose()
    {
        lock (_gate)
            Stop();
        Mute();
        Detach();
    }

    private sealed class Playback(ScreenPlayer owner, int width, int height)
        : ScreenPlayback<H264Frame>(6, BoundedChannelFullMode.Wait)
    {
        public bool WaitingForKeyFrame { get; private set; }
        private int _rendered;
        private TimeSpan? _origin;

        public bool Matches(H264Frame frame) => frame.Width == width && frame.Height == height;

        public void Write(H264Frame frame)
        {
            if (!WaitingForKeyFrame && Frames.Writer.TryWrite(frame))
                return;

            // 解码跟不上时保留已排队的连续帧，等下一个 IDR 再跳到直播位置。
            if (!WaitingForKeyFrame) DiagnosticLog.Warning("Playback", "H264 queue full");
            WaitingForKeyFrame = !frame.IsKeyFrame;
            if (WaitingForKeyFrame)
                return;
            Drain();
            Frames.Writer.TryWrite(frame with { Discontinuous = true });
        }

        public Task<SoftwareBitmap> CaptureAsync(CancellationToken token)
        {
            if (Volatile.Read(ref _rendered) == 0 || Player == null) throw new InvalidOperationException();
            return ScreenCapture.CopyAsync(Player, width, height, token);
        }

        public void Start()
        {
            var video = VideoEncodingProperties.CreateH264();
            video.Width = (uint)width;
            video.Height = (uint)height;
            video.FrameRate.Numerator = 30;
            video.FrameRate.Denominator = 1;
            base.Start(new VideoStreamDescriptor(video), 0, owner._element);
        }

        protected override MediaStreamSample CreateSample(H264Frame frame)
        {
            _origin ??= frame.Timestamp;
            var sample = MediaStreamSample.CreateFromBuffer(frame.Data.AsBuffer(), frame.Timestamp - _origin.Value);
            sample.Duration = frame.Duration;
            sample.KeyFrame = frame.IsKeyFrame;
            sample.Discontinuous = frame.Discontinuous;
            return sample;
        }

        protected override void OnFailed() => owner.Fail(this);

        protected override void OnRendered()
        {
            if (Interlocked.Exchange(ref _rendered, 1) == 0)
                owner.Played(this, width, height);
        }
    }

    private readonly record struct AudioFrame(byte[] Data, long Sequence, bool Discontinuous);

    private sealed class AudioPlayback(ScreenPlayer owner)
        : ScreenPlayback<AudioFrame>(8, BoundedChannelFullMode.DropOldest)
    {
        private const int SampleRate = 48_000;
        private long _received;
        private long _expected;
        private long _played;

        public void SetVolume(double volume)
        {
            if (Player != null)
            {
                Player.Volume = volume;
                return;
            }
            var format = AudioEncodingProperties.CreateAacAdts(SampleRate, 2, 128_000);
            Start(new AudioStreamDescriptor(format), volume);
        }

        public void Write(ReadOnlySpan<byte> frame, bool discontinuous) =>
            Frames.Writer.TryWrite(new AudioFrame(frame.ToArray(), _received++, discontinuous));

        protected override void OnFailed() => owner.AudioFailed(this);

        protected override MediaStreamSample CreateSample(AudioFrame frame)
        {
            // 以实际送往解码器的采样数计时。队列溢出或 PTS 跳变时直接恢复到直播位置。
            static TimeSpan Position(long frames) =>
                TimeSpan.FromTicks(frames * 1024 * TimeSpan.TicksPerSecond / SampleRate);

            var start = Position(_played++);
            var sample = MediaStreamSample.CreateFromBuffer(frame.Data.AsBuffer(), start);
            sample.Duration = Position(_played) - start;
            sample.Discontinuous = _played == 1 || frame.Discontinuous || frame.Sequence != _expected;
            _expected = frame.Sequence + 1;
            return sample;
        }
    }
}
