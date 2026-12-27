using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.ViewModels;

/// <summary>选中云服务时默认读取一页，跨页查找由用户发起。切换账号、分区或离开页面时取消旧请求。</summary>
[WinRT.GeneratedBindableCustomProperty([
    nameof(IsBusy), nameof(IsIdle), nameof(CanGoBack), nameof(CanGoForward), nameof(ShowPages),
    nameof(PageNumber), nameof(Message), nameof(ShowMessage), nameof(IsError), nameof(ShowWebLink),
    nameof(ProtectionSummary), nameof(ShowProtectionSummary), nameof(ShowVerification)
], [])]
internal sealed partial class CloudLibraryViewModel(
    Func<CloudLibrary, CloudService, CloudServiceItem, CancellationToken, Task<string?>> openItem)
    : ObservableObject
{
    private readonly Func<CloudLibrary, CloudService, CancellationToken, Task<bool>>? _verifyDevice;
    private readonly List<string?> _pages = [null];
    private readonly List<Task> _work = [];
    private CancellationTokenSource? _request;
    private CancellationTokenSource? _noteRequest;
    private CancellationTokenSource? _view;
    private string? _albumId;
    private int _index;

    public CloudLibraryViewModel(
        Func<CloudLibrary, CloudService, CloudServiceItem, CancellationToken, Task<string?>> openItem,
        Func<CloudLibrary, CloudService, CancellationToken, Task<bool>> verifyDevice) : this(openItem)
    {
        _verifyDevice = verifyDevice;
    }

    internal CloudLibrary? Library { get; private set; }
    [ObservableProperty]
    internal partial CloudService Service { get; private set; }
    internal CancellationToken ViewToken => _view?.Token ?? new CancellationToken(true);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack), nameof(CanGoForward), nameof(ShowPages))]
    [NotifyPropertyChangedFor(nameof(PageNumber), nameof(ShowWebLink), nameof(ShowVerification))]
    [NotifyPropertyChangedFor(nameof(ProtectionSummary), nameof(ShowProtectionSummary))]
    internal partial CloudServicePage? Page { get; private set; }

    private sealed record PageFailure(int Index, string? Cursor, bool RequiresVerification);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowVerification), nameof(ShowWebLink))]
    [NotifyPropertyChangedFor(nameof(ProtectionSummary), nameof(ShowProtectionSummary))]
    private partial PageFailure? FailedPage { get; set; }

    internal sealed record NoteDetail(CloudServiceItem Item, string? Text = null, string? Error = null,
        bool RequiresVerification = false, IReadOnlyList<CloudNoteImage>? Images = null);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowVerification), nameof(ShowWebLink))]
    internal partial NoteDetail? Note { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(CanGoBack), nameof(CanGoForward))]
    [NotifyPropertyChangedFor(nameof(ShowVerification), nameof(ShowWebLink))]
    [NotifyPropertyChangedFor(nameof(ProtectionSummary), nameof(ShowProtectionSummary))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMessage))]
    public partial string? Message { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMessage), nameof(ShowWebLink))]
    public partial bool IsError { get; private set; }

    public bool IsIdle => !IsBusy;
    public bool ShowMessage => !IsError && !string.IsNullOrEmpty(Message);
    public bool CanGoBack => IsIdle && PageSearch == null && _index > 0;
    public bool CanGoForward => IsIdle && PageSearch == null && Page?.NextPage != null;
    public bool ShowPages => PageSearch == null && (_index > 0 || Page?.NextPage != null);
    public bool ShowProtectionSummary => ProtectionSummary != null;
    public string? ProtectionSummary
    {
        get
        {
            if (Page is not { } page) return null;
            string? summary = null;
            if (page.ProtectedCount > 0)
            {
                summary = PageSearch == null
                    ? $"本页可查看 {page.Items.Count} 项，另有 {page.ProtectedCount} 项受保护。"
                    : $"已查页面中有 {page.ProtectedCount} 项受保护，已跳过。";
                if (page.HasIntegrityFailure) summary += "部分内容未通过解密校验。";
            }
            if (IsGallery) return GalleryProtectionSummary(summary);
            return summary ?? (page.RequiresVerification && PageSearch == null ? "本页有内容需要验证设备。" : null);
        }
    }
    private bool PageNeedsVerification => Page?.RequiresVerification == true || FailedPage?.RequiresVerification == true ||
        IsGallery && (ThumbnailNeedsVerification || GalleryNeedsPreflight);
    private bool CanVerify => _verifyDevice != null && Library?.SupportsVerification(Service) == true;
    internal bool VerifyInNote => Note?.RequiresVerification == true && CanVerify;
    public bool ShowVerification => PageNeedsVerification && CanVerify && !VerifyInNote &&
        (FailedPage?.RequiresVerification == true || !GalleryHasNewGrant);
    public bool ShowWebLink => IsError || ShowProtectionSummary || PageNeedsVerification ||
        Note?.RequiresVerification == true || MediaResult?.NeedsWebLink == true;
    public string PageNumber => $"第 {_index + 1} 页";

    internal void Select(CloudLibrary? library, CloudService service, string? albumId = null)
    {
        if (Library == library && Service == service && _albumId == albumId) return;
        CloseNote();
        _view?.Cancel();
        _view?.Dispose();
        _view = null;
        _request = null;
        IsSearchingPages = false;
        IsBusy = false;
        Library = library;
        Service = service;
        _albumId = albumId;
        ClearPages();
        Message = null;
        IsError = false;
        if (library == null) return;
        _view = CancellationTokenSource.CreateLinkedTokenSource(library.Lifetime);
        WatchGalleryVerification(library);
        Refresh();
    }

    private void ClearPages()
    {
        PageSearch = null;
        SavingMedia = null;
        MediaResult = null;
        FailedPage = null;
        _index = 0;
        _pages.Clear();
        _pages.Add(null);
        Page = null;
    }

    internal void Refresh()
    {
        if (IsGallery && FailedPage is { RequiresVerification: true } failed)
            Load(failed.Index, failed.Cursor);
        else if (GalleryHasNewGrant && Library is { } library && Page is { } page)
            Start(token => RefreshVerifiedGalleryAsync(library, page, token));
        else if (PageSearch is { } search) SearchPages(search.Query);
        else Load(_index, _pages[_index]);
    }

    internal void RetryNotes()
    {
        if (Service != CloudService.Notes) return;
        if (FailedPage is { } failed) Load(failed.Index, failed.Cursor);
        else Refresh();
    }

    internal void Previous()
    {
        if (CanGoBack) Load(_index - 1, _pages[_index - 1]);
    }

    internal void Next()
    {
        if (CanGoForward) Load(_index + 1, Page!.NextPage);
    }

    internal void Cancel() => _request?.Cancel();

    internal void VerifyDevice()
    {
        if ((!ShowVerification && !VerifyInNote) || Library is not { } library || _verifyDevice == null) return;
        if (IsGallery && Page is { } gallery && FailedPage?.RequiresVerification != true)
        {
            Start(token => VerifyGalleryAsync(library, gallery, token));
            return;
        }
        var note = Note;
        Start(async token =>
        {
            if (!await _verifyDevice(library, Service, token)) return;
            token.ThrowIfCancellationRequested();
            if (FailedPage is { RequiresVerification: true } failed)
                await LoadAsync(library, failed.Index, failed.Cursor, token);
            else if (PageSearch is { } search && Page?.RequiresVerification == true)
                await SearchPagesAsync(library, search.Query, token);
            else if (Page?.RequiresVerification == true)
            {
                await LoadAsync(library, _index, _pages[_index], token);
                token.ThrowIfCancellationRequested();
                if (note != null && Page?.Items.FirstOrDefault(item => item.Id == note.Item.Id) is { } selected)
                    _work.Add(ReadNoteAsync(library, selected));
            }
            else if (note is { RequiresVerification: true } && ReferenceEquals(note, Note))
                _work.Add(ReadNoteAsync(library, note.Item));
        });
    }

    private void Load(int index, string? cursor)
    {
        if (Library is { } library) Start(token => LoadAsync(library, index, cursor, token));
    }

    private async Task LoadAsync(CloudLibrary library, int index, string? cursor, CancellationToken token)
    {
        var service = Service;
        var albumId = _albumId;
        if (service == CloudService.Notes) CloseNote();
        // 待办的后续页可以撤销前页记录。中途失败或取消时，旧清单也不能再作为有效快照。
        if (service == CloudService.Todos) Page = null;
        FailedPage = null;
        CloudServicePage page;
        try
        {
            if (PageSearch != null)
                await WaitForLibraryRequestAsync(token);
            else if (PageSearchScope != null)
                _nextLibraryRequest = Environment.TickCount64 + LibraryRequestIntervalMs;
            page = await Task.Run(() => library.ListAsync(service, albumId, cursor, token), token);
        }
        catch (Exception error) when (error is CloudItemAccessException or CloudEncryptionException)
        {
            // 列表权限发生变化时，撤下旧页的摘要和缩略图。过期请求不能清空新视图。
            token.ThrowIfCancellationRequested();
            ClearPages();
            throw;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            FailedPage = new PageFailure(index, cursor, error is CloudVerificationRequiredException);
            throw;
        }
        token.ThrowIfCancellationRequested();
        if (page.NextPage != null && _pages.Take(index + 1).Contains(page.NextPage))
            throw new InvalidDataException("云服务分页重复。");
        if (index == _pages.Count) _pages.Add(cursor);
        else if (index < _pages.Count - 1) _pages.RemoveRange(index + 1, _pages.Count - index - 1);
        _index = index;
        PageSearch = null;
        MediaResult = null;
        // 同值空页可能共用空数组。让重读也触发换页通知，更新授权代次并隔离旧缩略图回调。
        if (IsGallery && page == Page) page = page with { Items = page.Items.ToList() };
        Page = page;
        Message = PageMessage(page);
    }

    private string? PageMessage(CloudServicePage page)
    {
        if (PageSearch != null)
            return page.InvalidCount > 0 ? $"已跳过 {page.InvalidCount} 项信息不完整或有冲突的内容。" : null;
        if (Service == CloudService.Notes && page.InvalidCount > 0)
            return $"有 {page.InvalidCount} 篇笔记的信息暂不完整或有冲突，已跳过。可继续翻页后返回或刷新。";
        if (page.InvalidCount > 0) return $"有 {page.InvalidCount} 项内容格式无法识别，已跳过。";
        if (page.RequiresVerification || page.ProtectedCount > 0 || page.Items.Count != 0) return null;
        if (page.NextPage != null || _index > 0) return "本页没有可显示的内容。";
        return Service switch
        {
            CloudService.Albums => "暂无相册",
            CloudService.Recordings => "暂无录音",
            CloudService.Notes => "暂无笔记",
            CloudService.Todos => "暂无待办",
            _ when _albumId == "videos" => "暂无视频",
            _ => "暂无照片或视频"
        };
    }

    internal void Open(CloudServiceItem item)
    {
        if (Library is not { } library || Page is not { } page ||
            !page.Items.Any(entry => ReferenceEquals(entry, item))) return;
        var service = Service;
        if (service == CloudService.Notes)
        {
            if (IsBusy || ViewToken.IsCancellationRequested) return;
            if (IsError)
            {
                FailedPage = null;
                IsError = false;
                Message = PageMessage(page);
            }
            // 正文加载不占用列表的忙碌状态，用户可以随时切换笔记或翻页。
            _noteRequest?.Cancel();
            _work.RemoveAll(task => task.IsCompleted);
            _work.Add(ReadNoteAsync(library, item));
            return;
        }
        StartMediaOperation(async token =>
        {
            string? path;
            try { path = await openItem(library, service, item, token); }
            catch (Exception error) when ((service is CloudService.Recordings or CloudService.Gallery) && IsRestricted(error))
            {
                token.ThrowIfCancellationRequested();
                MediaResult = null;
                RemoveRestrictedItem(page, item, error);
                throw;
            }
            token.ThrowIfCancellationRequested();
            if (path != null) MediaResult = null;
            Message = path == null ? PageMessage(page) : $"已保存到 {path}";
        });
    }

    internal static bool IsRestricted(Exception error) =>
        error is CloudItemAccessException or CloudEncryptionException { IsRoot: false, IsUnconfirmed: false };

    private void RemoveRestrictedItem(CloudServicePage page, CloudServiceItem item, Exception error)
    {
        // 服务拒绝后复核根目录时发现的保护状态，只能确定云盘权限。
        if (error is CloudEncryptionException { IsRoot: true }) return;
        SetPageAfterRemoval(page with
        {
            Items = page.Items.Where(entry => !ReferenceEquals(entry, item)).ToArray(),
            ProtectedCount = page.ProtectedCount + (IsRestricted(error) ? 1 : 0)
        });
    }

    internal void CloseNote()
    {
        _noteRequest?.Cancel();
        _noteRequest = null;
        Note = null;
    }

    private async Task ReadNoteAsync(CloudLibrary library, CloudServiceItem item, bool allowReload = true)
    {
        if (Page is not { } page) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ViewToken);
        _noteRequest = request;
        try
        {
            Note = new NoteDetail(item);
            var document = await Task.Run(() => library.ReadNoteWithImagesAsync(item, request.Token), request.Token);
            if (!request.IsCancellationRequested && _noteRequest == request &&
                CheckNoteVisibility(library, page, item, allowReload))
                Note = new NoteDetail(item, Text: document.Text, Images: document.Images);
        }
        catch (Exception error)
        {
            if (_noteRequest != request || request.IsCancellationRequested && !InvalidatesNote(error)) return;
            if (allowReload && !request.IsCancellationRequested &&
                error is CloudEncryptionException { IsUnconfirmed: true, IsRoot: false } &&
                TryReloadForReading(library, page, item)) return;
            ReportNoteFailure(library, page, item, error);
        }
        finally
        {
            if (_noteRequest == request) _noteRequest = null;
        }
    }

    private void Start(Func<CancellationToken, Task> operation)
    {
        if (IsBusy || ViewToken.IsCancellationRequested) return;
        _work.RemoveAll(task => task.IsCompleted);
        _work.Add(RunAsync(operation));
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ViewToken);
        _request = request;
        IsBusy = true;
        Message = null;
        IsError = false;
        try
        {
            await operation(request.Token);
        }
        catch (Exception) when (request.IsCancellationRequested)
        {
            if (_request == request && !ViewToken.IsCancellationRequested)
                Message = IsSearchingPages ? "已取消跨页查找。" :
                    Page == null || Service == CloudService.Notes && Page.Items.Count == 0
                        ? "已取消，可点击刷新重新加载。" : PageMessage(Page);
        }
        catch (Exception error)
        {
            IsError = true;
            Message = IsSearchingPages && error is InvalidDataException
                ? "跨页查找未完成。分页未继续或列表数据不完整，请稍后重试。"
                : (IsSearchingPages ? "跨页查找未完成。" : "") + FailureMessage(error, Service);
        }
        finally
        {
            if (_request == request)
            {
                // 取消或失败也可能已经读到撤权信息，复核原列表再恢复交互。
                if (Service == CloudService.Notes && Page is { } page &&
                    Library is { } library && !ViewToken.IsCancellationRequested)
                {
                    var visible = library.ReviewNotes(page);
                    if (Note is { } note && !visible.Items.Any(item => ReferenceEquals(item, note.Item))) CloseNote();
                    Page = visible;
                }
                _request = null;
                IsSearchingPages = false;
                IsBusy = false;
            }
        }
    }

    internal static string FailureMessage(Exception error, CloudService? service = null) => error switch
    {
        CloudVerificationRequiredException => "查看此内容需要验证设备。",
        CloudVerificationException or CloudContentIntegrityException or CloudGallerySearchException => error.Message,
        CloudItemAccessException => "当前账号无权查看此内容，请在小米云服务网页版查看。",
        CloudEncryptionException { IsRoot: true, IsUnconfirmed: true } => "暂时无法确认云盘访问权限，请稍后重试。",
        CloudEncryptionException { IsRoot: true } => "云盘根目录受保护，无法核对访问权限，请在小米云服务网页版查看。",
        CloudEncryptionException { IsUnconfirmed: true } when service == CloudService.Notes =>
            "无法确认笔记版本或访问权限，请刷新笔记后重试。",
        CloudEncryptionException { IsUnconfirmed: true } => "暂时无法确认此内容的保护状态，请稍后重试。",
        CloudEncryptionException => "此内容受保护，请在小米云服务网页版完成验证后查看。",
        CloudRecordingException or CloudLoginRequiredException or CloudFolderException => error.Message,
        TimeoutException or OperationCanceledException => "请求超时，请重试。",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.Gone }
            => "下载链接已失效或访问受限，请刷新后重试。",
        HttpRequestException { StatusCode: HttpStatusCode.PartialContent } when service == CloudService.Recordings =>
            "录音存储节点返回了分段响应（HTTP 206），请刷新录音列表后重试。",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } when service == CloudService.Recordings =>
            "找不到录音资源（HTTP 404），请刷新录音列表后重试。",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } =>
            "请求过于频繁（HTTP 429），请稍后重试。",
        HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } response =>
            $"小米云服务暂时不可用（HTTP {(int)response.StatusCode.Value}），请稍后重试。",
        HttpRequestException { StatusCode: { } code } when service == CloudService.Recordings =>
            $"录音请求未完成（HTTP {(int)code}），请稍后重试或在网页版查看。",
        HttpRequestException => "无法连接小米云服务，请检查网络后重试。",
        InvalidDataException when service == CloudService.Recordings => "录音信息或文件校验未通过，请刷新录音列表后重试。",
        InvalidDataException when service == CloudService.Notes => "笔记已变更或信息不完整，请刷新笔记后重试。",
        InvalidDataException => "云端内容已变更或数据不完整，请刷新后重试。",
        UnauthorizedAccessException or IOException => "无法写入文件，请检查文件夹权限和可用空间。",
        _ => "无法打开此内容，请刷新后重试。"
    };

    internal Task CloseAsync()
    {
        Select(null, Service);
        return Task.WhenAll(_work);
    }
}
