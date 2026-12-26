using Microsoft.UI.Input;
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
using Windows.System;
using Windows.UI.Core;
using static OhMyHyperConnect.Views.Ui;

namespace OhMyHyperConnect.Dialogs;

internal sealed partial class CloudItemDialog : ContentDialog, IAsyncDisposable
{
    internal enum PreviewAction { Preview, Playback, Original }

    private const string SaveJpegLabel = "另存 JPEG 副本";
    private readonly CloudLibrary _library;
    private readonly CloudService _service;
    private readonly CloudServiceItem _item;
    private readonly CancellationTokenSource _closed;
    private readonly Grid _preview = new();
    private readonly ProgressRing _busy = new() { Width = 28, Height = 28 };
    private readonly TextBlock _status = Detail().Live();
    private readonly HyperlinkButton _webLink;
    private readonly Button _play = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly CloudPhotoView? _photo;
    private ContentControl? _navigation;
    private CancellationTokenSource? _originalRequest;
    private CancellationTokenSource? _jpegRequest;
    private Task _loading = Task.CompletedTask;
    private Stream? _media;
    private IRandomAccessStream? _stream;
    private MediaSource? _source;
    private MediaPlayer? _player;
    private MediaPlayerElement? _element;

    internal Exception? AccessFailure { get; private set; }
    internal PreviewAction? VerificationTarget { get; private set; }
    internal PreviewAction? Resume { get; init; }

    internal CloudItemDialog(CloudLibrary library, CloudService service, CloudServiceItem item, CancellationToken token,
        CloudLibraryViewModel.GalleryPosition? gallery = null)
    {
        _library = library;
        _service = service;
        _item = item;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        var title = new TextBlock { Text = item.Name, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis }.Tip(item.Name);
        Title = service == CloudService.Gallery && gallery is { Count: > 1 }
            ? GalleryTitle(title, gallery) : title;
        CloseButtonText = "关闭";
        PrimaryButtonText = "保存原件";
        var metadata = CloudLibraryView.Metadata(item, detailed: true);
        if (service == CloudService.Recordings && CloudLibraryView.RecordingDescription(item) is { Length: > 0 } recording)
            metadata = metadata.Length > 0 ? $"{recording} · {metadata}" : recording;
        var info = Detail(metadata);
        info.Visibility = string.IsNullOrEmpty(metadata) ? Visibility.Collapsed : Visibility.Visible;
        _play.Content = Inline(8, Glyph("\uE768", 16),
            new TextBlock { Text = item.IsVideo ? "播放视频" : "试听录音" });
        _play.Visibility = item.IsVideo || service == CloudService.Recordings ? Visibility.Visible : Visibility.Collapsed;
        _play.Click += (_, _) =>
        {
            if (_loading.IsCompleted && !_closed.IsCancellationRequested)
                _loading = LoadAsync(PreviewAction.Playback);
        };
        _webLink = CloudPage.CreateWebLink(service);
        _busy.Visibility = _status.Visibility = _webLink.Visibility = Visibility.Collapsed;
        if (service == CloudService.Gallery && !item.IsVideo)
        {
            Resources["ContentDialogMaxWidth"] = 1640d;
            Resources["ContentDialogMaxHeight"] = 1400d;
            var feedback = Columns(8, [Auto, Star], _busy, _status.Centered());
            _photo = new CloudPhotoView(item.Name, info, feedback, _webLink, _closed.Token);
            _photo.Original.Click += ViewOriginal;
            PreviewKeyDown += _photo.HandleKey;
            Content = _photo.View;
        }
        else Content = Stack(10, info, _preview, _busy, _status, _webLink, _play);
        Style = Ui.Style("DefaultContentDialogStyle");
        Opened += (_, _) =>
        {
            if (Resume == PreviewAction.Original && _photo != null) _loading = LoadAsync(PreviewAction.Original);
            else if (Resume == PreviewAction.Playback && _photo == null) _loading = LoadAsync(PreviewAction.Playback);
            else if (service != CloudService.Recordings) _loading = LoadAsync(PreviewAction.Preview);
        };
        Closing += (_, _) =>
        {
            _closed.Cancel();
            _player?.Pause();
        };
    }

    private Grid GalleryTitle(TextBlock title, CloudLibraryViewModel.GalleryPosition gallery)
    {
        var position = Detail($"{gallery.Number} / {gallery.Count}").Centered()
            .Named($"第 {gallery.Number} 项，共 {gallery.Count} 项");
        _navigation = new ContentControl
        {
            IsTabStop = false,
            Content = Inline(4,
                StepButton("\uE76B", "上一张", "PageUp", gallery.Previous),
                position,
                StepButton("\uE76C", "下一张", "PageDown", gallery.Next))
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Handled || args.Key is not (VirtualKey.PageUp or VirtualKey.PageDown) ||
                Down(VirtualKey.Control) || Down(VirtualKey.Shift) || Down(VirtualKey.Menu) ||
                Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) return;
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown) Move(args.Key == VirtualKey.PageUp ? gallery.Previous : gallery.Next);
        };
        return Columns(8, [Star, Auto], title.Centered(), _navigation.Centered());

        static bool Down(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

        Button StepButton(string glyph, string label, string shortcut, Action? move) =>
            new Button { Content = Glyph(glyph, 16), Style = Ui.Style("SubtleButtonStyle"), IsEnabled = move != null }
                .Named(label).Tip($"{label}（{shortcut}）").OnClick((_, _) => Move(move));

        void Move(Action? move)
        {
            if (move == null || _closed.IsCancellationRequested || _navigation?.IsEnabled != true) return;
            _navigation.IsEnabled = false;
            move();
            Hide();
        }
    }

    private void ViewOriginal(object sender, RoutedEventArgs args)
    {
        if (_closed.IsCancellationRequested || _photo == null) return;
        if (_originalRequest != null)
        {
            _photo.Original.IsEnabled = false;
            _originalRequest.Cancel();
        }
        else if (_loading.IsCompleted && _media == null)
            _loading = LoadAsync(PreviewAction.Original);
    }

    private void SaveJpeg(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_closed.IsCancellationRequested || _photo == null || _media == null || AccessFailure != null) return;
        if (_jpegRequest != null)
        {
            IsSecondaryButtonEnabled = false;
            _jpegRequest.Cancel();
        }
        else if (_loading.IsCompleted) _loading = SaveJpegAsync(_photo);
    }

    private async Task SaveJpegAsync(CloudPhotoView photo)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, _library.Lifetime);
        _jpegRequest = request;
        if (_navigation != null) _navigation.IsEnabled = false;
        IsPrimaryButtonEnabled = false;
        SecondaryButtonText = "取消另存";
        _busy.Visibility = Visibility.Visible;
        _busy.IsActive = true;
        ShowStatus("正在另存 JPEG 副本…");
        try
        {
            var path = await photo.SaveJpegAsync(_item.Name, request.Token);
            if (!_closed.IsCancellationRequested)
                ShowStatus(path == null ? "已取消另存 JPEG 副本。" : $"JPEG 副本已保存到 {path}");
        }
        catch (Exception error) when (request.IsCancellationRequested || error is OperationCanceledException)
        {
            if (!_closed.IsCancellationRequested) ShowStatus("已取消另存 JPEG 副本。");
        }
        catch (Exception error)
        {
            ShowStatus(error switch
            {
                UnauthorizedAccessException => "没有写入权限，请选择其他文件夹。",
                IOException => "无法保存 JPEG 副本，请检查磁盘空间或选择其他文件夹。",
                OutOfMemoryException => "内存不足，请稍后重试或直接保存原件。",
                _ => "Windows 无法生成 JPEG 副本，可直接保存原件。"
            });
        }
        finally
        {
            _jpegRequest = null;
            if (!_closed.IsCancellationRequested)
            {
                _busy.IsActive = false;
                _busy.Visibility = Visibility.Collapsed;
                SecondaryButtonText = SaveJpegLabel;
                if (_navigation != null) _navigation.IsEnabled = true;
                IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = true;
            }
        }
    }

    private async Task LoadAsync(PreviewAction action)
    {
        if (AccessFailure != null || _closed.IsCancellationRequested) return;
        var play = action == PreviewAction.Playback;
        var original = action == PreviewAction.Original;
        using var request = original ? CancellationTokenSource.CreateLinkedTokenSource(_closed.Token) : null;
        _originalRequest = request;
        var token = request?.Token ?? _closed.Token;
        VerificationTarget = null;
        SecondaryButtonText = string.Empty;
        _play.IsEnabled = false;
        if (_photo != null)
        {
            _photo.Original.IsEnabled = original;
            if (original) _photo.Original.Content = "取消查看";
        }
        // 查看原图、播放与保存共用完整的原件。下载结束前不能再次发起保存请求。
        if (play || original) IsPrimaryButtonEnabled = false;
        _status.Visibility = _webLink.Visibility = Visibility.Collapsed;
        _busy.Visibility = Visibility.Visible;
        _busy.IsActive = true;
        try
        {
            if (play || original)
            {
                ShowStatus(original ? "正在下载并校验原图…" : "正在下载并校验原件…");
                _media = await Task.Run(() => CloudMediaFiles.OpenPreviewAsync(_item,
                    (output, ct) => _library.DownloadAsync(_item, output, ct), token), token);
                token.ThrowIfCancellationRequested();
                _stream = new PreviewStream(_media).AsRandomAccessStream();
                if (original)
                {
                    ShowStatus("正在打开原图…");
                    await _photo!.ShowAsync(_stream, original: true, token, allowJpegCopy: true);
                    // 笔记图片也使用原图查看器。只有相册详情取得并打开已校验的原件后才提供另存操作。
                    if (!token.IsCancellationRequested && _photo.CanSaveJpeg)
                    {
                        SecondaryButtonText = SaveJpegLabel;
                        SecondaryButtonClick += SaveJpeg;
                    }
                }
                else Play(_stream, token);
                _play.Visibility = _status.Visibility = Visibility.Collapsed;
            }
            else await LoadThumbnailAsync(token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            if (!_closed.IsCancellationRequested)
            {
                _stream?.Dispose();
                _stream = null;
                if (_media != null) await _media.DisposeAsync();
                _media = null;
                ShowStatus("已取消查看原图。");
            }
        }
        catch (CloudVerificationRequiredException)
        {
            _webLink.Visibility = Visibility.Visible;
            if (play) _play.Visibility = Visibility.Collapsed;
            if (Resume != action && _library.SupportsVerification(_service))
            {
                VerificationTarget = action;
                SecondaryButtonText = "验证设备";
                ShowStatus(action switch
                {
                    PreviewAction.Original => "验证设备后可继续查看原图。",
                    PreviewAction.Playback => "验证设备后可继续播放。",
                    _ => "验证设备后可继续预览。"
                });
            }
            else ShowStatus("暂时无法验证此内容，请在小米云服务网页版查看。");
        }
        catch (Exception error)
        {
            if (original && _media != null)
            {
                ShowStatus(error switch
                {
                    InvalidDataException => "图片尺寸超出查看范围，可直接保存原件。",
                    _ when Path.GetExtension(_item.Name).ToLowerInvariant() is ".heic" or ".heif" =>
                        "Windows 无法解码原图，请检查 HEIF 图像扩展和 HEVC 视频扩展，或直接保存原件。",
                    _ => "Windows 无法显示这张原图，可保存原件后打开。"
                });
            }
            else ShowStatus(CloudLibraryViewModel.FailureMessage(error, _service));
            // 预览地址可能单独过期。播放或查看原图时确认原件受限才撤下本项。
            if ((play || original) && CloudLibraryViewModel.IsRestricted(error))
            {
                AccessFailure = error;
                _play.Visibility = Visibility.Collapsed;
                _preview.Children.Clear();
                _photo?.Clear();
            }
            if (error is CloudEncryptionException or CloudItemAccessException or CloudRecordingException or
                CloudContentIntegrityException or HttpRequestException or InvalidDataException)
                _webLink.Visibility = Visibility.Visible;
            if (play && _media != null) PlaybackFailed();
        }
        finally
        {
            _originalRequest = null;
            if (_photo != null)
            {
                _photo.Original.Content = "查看原图";
                _photo.Original.IsEnabled = AccessFailure == null && VerificationTarget != PreviewAction.Original;
                if (_media != null || AccessFailure != null) _photo.Original.Visibility = Visibility.Collapsed;
            }
            _busy.IsActive = false;
            _busy.Visibility = Visibility.Collapsed;
            _play.IsEnabled = IsPrimaryButtonEnabled = AccessFailure == null;
        }
    }

    private async Task LoadThumbnailAsync(CancellationToken token)
    {
        var bytes = await _library.GetThumbnailAsync(_item, true, token);
        token.ThrowIfCancellationRequested();
        if (bytes == null)
        {
            ShowStatus(_photo == null ? "暂无预览，可保存原件。" : "暂无预览，可查看原图。");
            return;
        }
        if (_photo != null)
        {
            using var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
            try { await _photo.ShowAsync(stream, false, token); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                ShowStatus("无法显示预览，可查看原图。");
            }
            return;
        }
        var source = await CloudLibraryView.DecodeAsync(bytes, 1440, token);
        token.ThrowIfCancellationRequested();
        _preview.Children.Add(new Image { Source = source, Stretch = Stretch.Uniform, MaxHeight = 420 }
            .Named(_item.Name));
    }

    private void Play(IRandomAccessStream stream, CancellationToken token)
    {
        _source = MediaSource.CreateFromStream(stream, MediaType(_item));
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

    // 解码器只借用流。临时文件由对话框持有，以便查看或播放后直接保存。
    private sealed class PreviewStream(Stream media) : Stream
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
        // FileStream 的 WinRT 包装不支持克隆。先停止解码，再从头复用已校验的同一个流。
        await StopPreviewAsync();
        if (_media is not { CanRead: true, CanSeek: true }) return null;
        _media.Position = 0;
        return _media;
    }

    private async Task StopPreviewAsync()
    {
        try
        {
            await _loading;
            if (_photo != null) await _photo.StopAsync();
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
            _preview.Children.Clear();
        }
        finally
        {
            _stream?.Dispose();
            _stream = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using (_closed)
        {
            try
            {
                await _closed.CancelAsync();
                await StopPreviewAsync();
            }
            finally
            {
                if (_media != null) await _media.DisposeAsync();
            }
        }
    }
}
