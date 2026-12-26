using System.Threading.Channels;
using Microsoft.UI.Xaml.Controls;
using OhMyHyperConnect.Diagnostics;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace OhMyHyperConnect.Devices;

// 音视频各有一路实时源。手机未发送音频或本机无法解码声音时，视频仍可独立推进。
internal abstract class ScreenPlayback<T>(int capacity, BoundedChannelFullMode fullMode) : IDisposable
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);
    private readonly SemaphoreSlim _sampleGate = new(1, 1);
    private MediaStreamSource? _stream;
    private MediaSource? _source;
    private MediaPlayerElement? _element;
    private int _failed;
    private long _supplied;
    private long _rendered;
    protected MediaPlayer? Player { get; private set; }
    protected readonly Channel<T> Frames = Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
    {
        FullMode = fullMode,
        SingleWriter = true
    });

    public void Complete()
    {
        Frames.Writer.TryComplete();
        Drain();
    }

    protected void Drain()
    {
        while (Frames.Reader.TryRead(out _)) { }
    }

    protected void Start(IMediaStreamDescriptor descriptor, double volume, MediaPlayerElement? element = null)
    {
        _element = element;
        _stream = new MediaStreamSource(descriptor)
        {
            IsLive = true,
            CanSeek = false,
            BufferTime = TimeSpan.Zero
        };
        _stream.Starting += static (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        _stream.SampleRequested += SampleRequested;
        _stream.Closed += Closed;
        _source = MediaSource.CreateFromMediaStreamSource(_stream);
        Player = new MediaPlayer { RealTimePlayback = true, Volume = volume };
        Player.MediaFailed += MediaFailed;
        if (element != null)
        {
            _stream.SampleRendered += SampleRendered;
            element.SetMediaPlayer(Player);
            element.Source = _source;
        }
        else
        {
            Player.CommandManager.IsEnabled = false;
            Player.Source = _source;
        }
        Player.Play();
        DiagnosticLog.Info("Playback", $"{typeof(T).Name} Play");
    }

    protected abstract MediaStreamSample CreateSample(T frame);
    protected abstract void OnFailed();
    protected virtual void OnRendered() { }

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
                // 预取请求可能重叠，必须按出队顺序交付并完成延迟请求。
                while (!await _sampleGate.WaitAsync(ProgressInterval).ConfigureAwait(false))
                    request.ReportSampleProgress(0);
                entered = true;
                var frame = await ReadFrameAsync(request).ConfigureAwait(false);
                var sample = CreateSample(frame);
                request.Sample = sample;
                _supplied++;
                if (DiagnosticLog.Enabled && (_supplied <= 3 || _supplied % 120 == 0))
                    DiagnosticLog.Info("Playback", $"{typeof(T).Name} supplied={_supplied} ptsMs={sample.Timestamp.TotalMilliseconds:F1} key={sample.KeyFrame} discontinuous={sample.Discontinuous}");
            }
            finally
            {
                deferral.Complete();
            }
        }
        catch (ChannelClosedException)
        {
            // 停止、静音或切换尺寸时，以空样本结束尚未完成的请求。
        }
        catch (Exception error)
        {
            DiagnosticLog.Warning("Playback", $"{typeof(T).Name} sample {error.GetType().Name} hr=0x{error.HResult:X8}");
            Fail();
        }
        finally
        {
            if (entered) _sampleGate.Release();
        }
    }

    private async ValueTask<T> ReadFrameAsync(MediaStreamSourceSampleRequest request)
    {
        if (Frames.Reader.TryRead(out var frame))
            return frame;

        // 等待恢复关键帧或手机恢复推音频时，持续报告进度。每次超时仍等待同一次读取。
        var pending = Frames.Reader.ReadAsync().AsTask();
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
        var count = Interlocked.Increment(ref _rendered);
        if (DiagnosticLog.Enabled && (count <= 3 || count % 120 == 0))
            DiagnosticLog.Info("Playback", $"{typeof(T).Name} rendered={count}");
        OnRendered();
    }

    private void Closed(MediaStreamSource sender, MediaStreamSourceClosedEventArgs args)
    {
        DiagnosticLog.Warning("Playback", $"{typeof(T).Name} closed={args.Request.Reason}");
        Fail();
    }

    private void MediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        DiagnosticLog.Warning("Playback", $"{typeof(T).Name} failed={args.Error} hr=0x{args.ExtendedErrorCode?.HResult:X8}");
        Fail();
    }

    private void Fail()
    {
        if (Interlocked.Exchange(ref _failed, 1) == 0) OnFailed();
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _failed, 1);
        DiagnosticLog.Info("Playback", $"{typeof(T).Name} end supplied={_supplied} rendered={_rendered}");
        Complete();
        using var player = Player;
        using var source = _source;
        Player = null;
        _source = null;
        if (_stream != null)
        {
            _stream.SampleRequested -= SampleRequested;
            if (_element != null) _stream.SampleRendered -= SampleRendered;
            _stream.Closed -= Closed;
            _stream = null;
        }
        if (player == null) return;
        player.MediaFailed -= MediaFailed;
        if (_element == null)
        {
            player.IsMuted = true;
            player.Source = null;
            return;
        }
        if (_element.MediaPlayer != player) return;
        try
        {
            if (player.PlaybackSession.CanPause)
                player.Pause();
        }
        finally
        {
            _element.Source = null;
            _element.SetMediaPlayer(null);
        }
    }
}
