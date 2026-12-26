using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.ViewModels;
using OhMyHyperConnect.Views;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Dialogs;

internal sealed partial class CloudItemDialog : ContentDialog, IAsyncDisposable
{
    internal enum PreviewAction { Preview, Playback }

    private readonly CloudLibrary _library;
    private readonly CloudService _service;
    private readonly CloudServiceItem _item;
    private readonly CancellationTokenSource _closed;
    private readonly Grid _preview = new();
    private readonly ProgressRing _busy = new() { Width = 28, Height = 28 };
    private readonly TextBlock _status = Detail().Live();
    private readonly HyperlinkButton _webLink;
    private readonly Button _play = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private Task _loading = Task.CompletedTask;
    private Stream? _media;
    private IRandomAccessStream? _stream;
    private MediaSource? _source;
    private MediaPlayer? _player;
    private MediaPlayerElement? _element;

    internal Exception? AccessFailure { get; private set; }
    internal PreviewAction? VerificationTarget { get; private set; }
    internal PreviewAction? Resume { get; init; }

    internal CloudItemDialog(CloudLibrary library, CloudService service, CloudServiceItem item, CancellationToken token)
    {
        _library = library;
        _service = service;
        _item = item;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        Style = Ui.Style("DefaultContentDialogStyle");
        Title = new TextBlock { Text = item.Name, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis }.Tip(item.Name);
        CloseButtonText = "关闭";
        PrimaryButtonText = "保存原件";
        var metadata = CloudLibraryView.Metadata(item);
        if (service == CloudService.Recordings && item.Description != null)
            metadata = $"{item.Description} · {metadata}";
        var info = Detail(metadata);
        info.Visibility = string.IsNullOrEmpty(metadata) ? Visibility.Collapsed : Visibility.Visible;
        _play.Content = Inline(8, Glyph("\uE768", 16),
            new TextBlock { Text = item.IsVideo ? "播放视频" : "试听录音" });
        _play.Visibility = item.IsVideo || service == CloudService.Recordings ? Visibility.Visible : Visibility.Collapsed;
        _play.Click += (_, _) =>
        {
            if (_loading.IsCompleted && !_closed.IsCancellationRequested)
                _loading = LoadAsync(play: true);
        };
        _webLink = CloudPage.CreateWebLink(service);
        _busy.Visibility = _status.Visibility = _webLink.Visibility = Visibility.Collapsed;
        Content = Stack(10, info, _preview, _busy, _status, _webLink, _play);
        Opened += (_, _) =>
        {
            if (Resume == PreviewAction.Playback) _loading = LoadAsync(play: true);
            else if (service != CloudService.Recordings) _loading = LoadAsync(play: false);
        };
        Closing += (_, _) =>
        {
            _closed.Cancel();
            _player?.Pause();
        };
    }

    private async Task LoadAsync(bool play)
    {
        if (AccessFailure != null) return;
        var token = _closed.Token;
        VerificationTarget = null;
        SecondaryButtonText = string.Empty;
        _play.IsEnabled = false;
        // 试听与保存共用完整的原件。在途下载结束前不能再次发起保存请求。
        if (play) IsPrimaryButtonEnabled = false;
        _status.Visibility = _webLink.Visibility = Visibility.Collapsed;
        _busy.Visibility = Visibility.Visible;
        _busy.IsActive = true;
        try
        {
            if (play)
            {
                ShowStatus("正在下载并校验原件…");
                await PlayAsync(token);
                _play.Visibility = _status.Visibility = Visibility.Collapsed;
            }
            else
            {
                var bytes = await _library.GetThumbnailAsync(_item, true, token);
                if (bytes == null) ShowStatus("暂无预览，可保存原件。");
                else
                {
                    var source = await CloudLibraryView.DecodeAsync(bytes, 1440, token);
                    token.ThrowIfCancellationRequested();
                    _preview.Children.Add(new Image { Source = source, Stretch = Stretch.Uniform, MaxHeight = 420 }
                        .Named(_item.Name));
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        catch (CloudVerificationRequiredException)
        {
            _webLink.Visibility = Visibility.Visible;
            if (play) _play.Visibility = Visibility.Collapsed;
            var action = play ? PreviewAction.Playback : PreviewAction.Preview;
            if (Resume != action && _library.SupportsVerification(_service))
            {
                VerificationTarget = action;
                SecondaryButtonText = "验证设备";
                ShowStatus(play ? "验证设备后可继续播放。" : "验证设备后可继续预览。");
            }
            else ShowStatus("暂时无法验证此内容，请在小米云服务网页版查看。");
        }
        catch (Exception error)
        {
            ShowStatus(CloudLibraryViewModel.FailureMessage(error, _service));
            if (_service == CloudService.Recordings && CloudLibraryViewModel.IsRestricted(error))
            {
                AccessFailure = error;
                _play.Visibility = Visibility.Collapsed;
            }
            if (error is CloudEncryptionException or CloudItemAccessException or CloudRecordingException or
                CloudContentIntegrityException or HttpRequestException or InvalidDataException)
                _webLink.Visibility = Visibility.Visible;
            if (play && _media != null) PlaybackFailed();
        }
        finally
        {
            _busy.IsActive = false;
            _busy.Visibility = Visibility.Collapsed;
            _play.IsEnabled = IsPrimaryButtonEnabled = AccessFailure == null;
        }
    }

    private async Task PlayAsync(CancellationToken token)
    {
        _media = await Task.Run(() => CloudMediaFiles.OpenPreviewAsync(_item,
            (output, ct) => _library.DownloadAsync(_item, output, ct), token), token);
        token.ThrowIfCancellationRequested();
        _stream = new PlaybackStream(_media).AsRandomAccessStream();
        _source = MediaSource.CreateFromStream(_stream, MediaType(_item));
        _player = new MediaPlayer();
        var dispatcher = DispatcherQueue;
        _player.MediaFailed += (_, args) =>
        {
            var failure = args.Error;
            dispatcher.TryEnqueue(() =>
            {
                if (!token.IsCancellationRequested) PlaybackFailed(failure);
            });
        };
        _element = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true,
            Height = _item.IsVideo ? 300 : 96,
            Stretch = Stretch.Uniform
        }.Named(_item.Name);
        _element.SetMediaPlayer(_player);
        _preview.Children.Clear();
        _preview.Children.Add(_element);
        _element.Source = _source;
        _player.Play();
    }

    private static string MediaType(CloudServiceItem item) => Path.GetExtension(item.Name).ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg",
        ".aac" => "audio/aac",
        ".wav" => "audio/wav",
        ".amr" => "audio/amr",
        ".flac" => "audio/flac",
        ".3gp" or ".3gpp" => item.IsVideo ? "video/3gpp" : "audio/3gpp",
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        _ => item.IsVideo ? "video/mp4" : "audio/mp4"
    };

    private void ShowStatus(string text)
    {
        _status.Text = text;
        _status.Visibility = Visibility.Visible;
    }

    private void PlaybackFailed(MediaPlayerError error = MediaPlayerError.Unknown)
    {
        _play.Visibility = Visibility.Collapsed;
        var reason = error switch
        {
            MediaPlayerError.DecodingError => "Windows 无法解码这份原件",
            MediaPlayerError.SourceNotSupported => "Windows 不支持此媒体格式",
            MediaPlayerError.Aborted => "播放已中止",
            MediaPlayerError.NetworkError => "播放时网络连接中断",
            _ => "无法播放这份原件"
        };
        ShowStatus($"{reason}，可保存原件后打开。");
    }

    // MediaSource 结束时会一并关闭传入的流。临时文件由对话框持有，以便试听后直接保存。
    private sealed class PlaybackStream(Stream media) : Stream
    {
        public override bool CanRead => media.CanRead;
        public override bool CanSeek => media.CanSeek;
        public override bool CanWrite => false;
        public override long Length => media.Length;
        public override long Position { get => media.Position; set => media.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => media.Seek(offset, origin);
        public override int Read(byte[] buffer, int offset, int count) => media.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            media.ReadAsync(buffer, offset, count, token);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            media.ReadAsync(buffer, token);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal async Task<Stream?> OpenDownloadedMediaAsync()
    {
        await _loading;
        // FileStream 的 WinRT 包装不支持克隆。先停止解码，再从头复用已校验的同一个流。
        StopPlayback();
        if (_media is not { CanRead: true, CanSeek: true }) return null;
        _media.Position = 0;
        return _media;
    }

    private void StopPlayback()
    {
        if (_element != null)
        {
            _element.Source = null;
            _element.SetMediaPlayer(null);
            _element = null;
        }
        _player?.Dispose();
        _player = null;
        _source?.Dispose();
        _source = null;
    }

    public async ValueTask DisposeAsync()
    {
        using (_closed)
        {
            try
            {
                await _closed.CancelAsync();
                await _loading;
                StopPlayback();
            }
            finally
            {
                _stream?.Dispose();
                if (_media != null) await _media.DisposeAsync();
            }
        }
    }
}
