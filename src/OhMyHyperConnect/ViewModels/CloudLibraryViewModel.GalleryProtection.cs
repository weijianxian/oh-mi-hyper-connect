using CommunityToolkit.Mvvm.ComponentModel;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Diagnostics;

namespace OhMyHyperConnect.ViewModels;

internal sealed partial class CloudLibraryViewModel
{
    private bool IsGallery => Service is CloudService.Gallery or CloudService.Albums;
    private CancellationToken? _refreshingGallery;
    private long _galleryPageVersion;
    private CloudServicePage? _localMediaPage;
    internal event Action? GalleryPreviewsExpired;
    internal bool RefreshingGalleryAccess => _request != null && _refreshingGallery == _request.Token;
    private bool GalleryHasNewGrant => IsGallery && Page != null &&
        Library?.GetVerificationVersion(Service) is long version && version > 0 && version != _galleryPageVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowVerification), nameof(ShowWebLink))]
    [NotifyPropertyChangedFor(nameof(ProtectionSummary), nameof(ShowProtectionSummary))]
    private partial bool ThumbnailNeedsVerification { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProtectionSummary), nameof(ShowProtectionSummary), nameof(ShowWebLink))]
    private partial bool ThumbnailIntegrityFailure { get; set; }

    private void WatchGalleryVerification(CloudLibrary library)
    {
        if (!IsGallery || SynchronizationContext.Current is not { } context) return;
        var view = ViewToken;
        void Changed() => context.Post(_ =>
        {
            if (view.IsCancellationRequested || Library != library || Page is not { } page) return;
            if (library.GetVerificationVersion(Service) == 0)
            {
                ThumbnailNeedsVerification = page.Items.Any(library.RequiresGalleryPreviewVerification);
                if (ThumbnailNeedsVerification) GalleryPreviewsExpired?.Invoke();
            }
            OnPropertyChanged(nameof(ShowVerification));
            OnPropertyChanged(nameof(ProtectionSummary));
            OnPropertyChanged(nameof(ShowProtectionSummary));
            OnPropertyChanged(nameof(ShowWebLink));
        }, null);
        library.VerificationChanged += Changed;
        view.Register(() => library.VerificationChanged -= Changed);
    }

    private void SetPageAfterRemoval(CloudServicePage page)
    {
        // 本地撤下受限项仍沿用原页的授权代次，直到真正刷新列表。
        if (IsGallery && Library is { } library)
            page = page with
            {
                RequiresVerification = page.HasLockedGalleryItems || page.Items.Any(library.RequiresGalleryPreviewVerification)
            };
        _localMediaPage = page;
        try { Page = page; }
        finally { _localMediaPage = null; }
    }

    partial void OnPageChanging(CloudServicePage? value)
    {
        if (value == null || !IsGallery) _galleryPageVersion = 0;
        else if (!ReferenceEquals(value, _localMediaPage))
            _galleryPageVersion = Library?.GetVerificationVersion(Service) ?? 0;
        ThumbnailNeedsVerification = false;
        ThumbnailIntegrityFailure = false;
    }

    // 只有媒体标记的原件需要先读取分块清单。预览有独立信封时可直接验证。
    private bool GalleryNeedsPreflight =>
        Service == CloudService.Gallery && Page is { RequiresVerification: false } page &&
        !ThumbnailNeedsVerification && Library is { SupportsMediaAccessCheck: true } library &&
        library.GetVerificationVersion(Service) == 0 && page.Items.Any(CanCheckGalleryOriginal);

    private static bool CanCheckGalleryOriginal(CloudServiceItem item) =>
        item.IsProtected && item.Size > 0 && item.Sha1 is { Length: 40 } hash && hash.All(char.IsAsciiHexDigit);

    private string? GalleryProtectionSummary(string? summary)
    {
        if (Page is { UnsupportedGalleryCount: > 0 } page)
            summary += $"其中 {page.UnsupportedGalleryCount} 项的加密信息不完整或格式暂不支持。";
        // 失败页的验证要求由错误消息说明，当前显示的旧页不能替它判断授权状态。
        if (FailedPage?.RequiresVerification == true) return summary;
        if (GalleryHasNewGrant) return IsIdle ? "设备已验证，请刷新相册以更新内容。" : null;
        if (ThumbnailIntegrityFailure) summary += "部分预览未通过解密校验。";
        if (!PageNeedsVerification)
        {
            if (Page is { Items.Count: 0, ProtectedCount: > 0, UnsupportedGalleryCount: 0, HasIntegrityFailure: false })
                summary += "这些项目受相册访问权限限制。";
            return summary;
        }
        if (!CanVerify) return summary ?? "部分内容受保护，请在小米云服务网页版查看。";
        if (GalleryNeedsPreflight) return summary + "部分原件已加密，点击「验证设备」核对原件并继续。";
        if (Page is { HasLockedGalleryItems: true }) return summary + "验证设备以查看加密内容。";
        return summary + (Service == CloudService.Albums
            ? "部分相册封面已加密，验证设备后可查看。"
            : "部分照片或视频的预览已加密，验证设备后可查看。");
    }

    internal void ReportProtectedThumbnail(CloudServicePage page, long version, Exception error)
    {
        if (!IsGallery || !ReferenceEquals(Page, page) || ViewToken.IsCancellationRequested || Library is not { } library)
            return;
        var current = library.GetVerificationVersion(Service);
        // 同页读取期间授权到期，仍接受明确的验证要求。其他代次的校验结果一律丢弃。
        if (error is CloudVerificationRequiredException && (version == current || version > 0 && current == 0))
            ThumbnailNeedsVerification = true;
        else if (error is CloudContentIntegrityException && version == current)
            ThumbnailIntegrityFailure = true;
    }

    private async Task VerifyGalleryAsync(CloudLibrary library, CloudServicePage page, CancellationToken token)
    {
        if (GalleryNeedsPreflight && !await CheckGalleryOriginalsAsync(library, page, token)) return;
        if (await _verifyDevice!(library, Service, token))
            await RefreshVerifiedGalleryAsync(library, page, token);
    }

    private async Task<bool> CheckGalleryOriginalsAsync(CloudLibrary library, CloudServicePage page, CancellationToken token)
    {
        Message = "正在核对受保护的原件…";
        Exception? failure = null;
        foreach (var item in page.Items.Where(CanCheckGalleryOriginal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await library.VerifyMediaAccessAsync(item, token);
                token.ThrowIfCancellationRequested();
                Message = "此原件已通过验证。";
                return false;
            }
            catch (CloudVerificationRequiredException)
            {
                // 只有确认了该原件的信封、大小、摘要及完整清单，才可进入验证码对话框。
                token.ThrowIfCancellationRequested();
                Message = null;
                return true;
            }
            catch (Exception error) when (error is InvalidDataException or CloudContentIntegrityException or
                CloudEncryptionException { IsUnconfirmed: true, IsRoot: false })
            {
                // 单项清单无效时继续找可验证的原件，列表中可用的预览仍然保留。
                failure ??= error;
            }
            catch (Exception error) when (IsRestricted(error))
            {
                token.ThrowIfCancellationRequested();
                RemoveRestrictedItem(page, item, error);
                throw;
            }
        }
        throw failure ?? new InvalidDataException();
    }

    private void StartMediaOperation(Func<CancellationToken, Task> operation) => Start(async token =>
    {
        var view = ViewToken;
        string? mediaError = null;
        try { await operation(token); }
        catch (Exception error) when (!token.IsCancellationRequested && GalleryHasNewGrant)
        {
            mediaError = FailureMessage(error, Service);
        }

        // 预览、连续看图和整批保存仍持有原条目，等原操作结束后再替换网格。
        if (!token.IsCancellationRequested && GalleryHasNewGrant && Library is { } library && Page is { } page)
        {
            try { await RefreshVerifiedGalleryAsync(library, page, token); }
            catch (Exception) when (mediaError != null)
            {
                // 刷新失败或被取消时，优先报告已经发生的媒体操作错误。
            }
        }
        if (mediaError != null && !view.IsCancellationRequested)
        {
            IsError = true;
            Message = mediaError;
        }
    });

    private async Task RefreshVerifiedGalleryAsync(CloudLibrary library, CloudServicePage page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(page, Page) || Library != library) return;
        var view = ViewToken;
        var result = MediaResult;
        var message = Message == PageMessage(page) ? null : Message;
        _refreshingGallery = token;
        try
        {
            if (PageSearch == null)
                await LoadAsync(library, _index, _pages[_index], token);
            else if (page.HasLockedGalleryItems)
                await SearchPagesAsync(library, PageSearch.Query, token);
            else
            {
                // 仅封面或预览被锁时复用已授权条目，避免重新遍历多页搜索结果。
                Page = page with
                {
                    Items = page.Items.ToList(),
                    RequiresVerification = page.Items.Any(library.RequiresGalleryPreviewVerification)
                };
            }

            token.ThrowIfCancellationRequested();
            if (DiagnosticLog.Enabled && Page is { } refreshed)
                DiagnosticLog.Info("CloudGallery", $"verifiedRefresh visible={refreshed.Items.Count} protected={refreshed.ProtectedCount} " +
                    $"unsupported={refreshed.UnsupportedGalleryCount} verify={refreshed.RequiresVerification} integrity={refreshed.HasIntegrityFailure}");
            if (message != null) Message = message;
        }
        catch (Exception error) when (!view.IsCancellationRequested && (message != null || result != null))
        {
            // 保存已经提交，后续刷新失败或被取消不能覆盖保存路径、结果或触发重试。
            IsError = !token.IsCancellationRequested;
            var status = IsError ? "相册刷新失败。" + FailureMessage(error, Service) : "已取消刷新相册。";
            Message = message == null ? status : $"{message}。{status}";
        }
        finally
        {
            if (!view.IsCancellationRequested && result != null && MediaResult == null)
            {
                var pending = UniqueGalleryItems(result.Remaining).ToHashSet();
                var remaining = UniqueGalleryItems(Page?.Items ?? []).Where(pending.Contains).ToArray();
                MediaResult = result with { Remaining = remaining };
            }
            if (_refreshingGallery == token) _refreshingGallery = null;
        }
    }

    // 验证后仅将唯一且可核对的旧条目与新网格原对象匹配，多选和未完成的保存使用同一规则。
    internal static IEnumerable<CloudServiceItem> UniqueGalleryItems(IEnumerable<CloudServiceItem> items)
    {
        foreach (var group in items.GroupBy(item => item.Id, StringComparer.Ordinal))
        {
            if (group.Count() != 1) continue;
            var item = group.Single();
            if (!string.IsNullOrWhiteSpace(item.Id) && !string.IsNullOrWhiteSpace(item.Name) &&
                item.Size is >= 0 && item.Sha1 is { Length: 40 } hash && hash.All(char.IsAsciiHexDigit))
                yield return item;
        }
    }
}
