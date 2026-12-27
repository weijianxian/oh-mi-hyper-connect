using System.Security.Cryptography;
using System.Web;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Tests;

public sealed partial class XiaomiDriveTests
{
    [TestMethod]
    public async Task GallerySearchRefreshesLockedResultsAfterVerificationRenewsSession()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var key = RandomNumberGenerator.GetBytes(32);
        var photo = ProtectGalleryFile(Png, key);
        var suggestion = await GallerySearchSuggestionAsync(drive, photo.Row());
        var locked = await drive.ListGallerySearchAsync(suggestion, null, default);
        Assert.IsTrue(locked.HasLockedGalleryItems);
        Assert.IsEmpty(locked.Items);

        // 发送验证码时发现旧凭据过期，复核根目录后续期，用户重新发码并验证。
        _routes[AccountProtection] = _ => Json(new { code = 401 });
        RejectCurrentServiceAtRoot();
        var retry = await Assert.ThrowsExactlyAsync<CloudVerificationException>(() =>
            drive.RequestVerificationCodeAsync(CloudService.Gallery, default));
        Assert.IsTrue(retry.RequiresNewCode);
        Assert.AreEqual(2, _exchanges);
        RegisterGalleryVerification(request => GalleryTicket(request, key));
        await VerifyGalleryAsync(drive);
        Assert.IsTrue(drive.GetVerificationVersion(CloudService.Gallery) > 0);

        var before = _requests;
        var refreshed = await drive.ListGallerySearchAsync(suggestion, null, default);
        Assert.AreEqual(before + 2, _requests);
        Assert.IsFalse(refreshed.RequiresVerification);
        Assert.AreEqual(FileItem.Id, refreshed.Items.Single().Id);
    }

    [TestMethod]
    public async Task GallerySearchKeepsOriginalCursorAcrossConsecutiveRenewals()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var row = new { id = FileItem.Id, type = "image", fileName = "照片.png", size = Png.Length };
        var suggestion = await GallerySearchSuggestionAsync(drive, row, more: true);

        // 首次读取结果时续期，随后在两页之间由另一个只读操作再次续期。
        var result = _routes["/gallery/user/result"];
        _routes["/gallery/user/result"] = request => _exchanges == 1 ? Json(new { code = 401 }) : result(request);
        RejectCurrentServiceAtRoot();
        var first = await drive.ListGallerySearchAsync(suggestion, null, default);
        Assert.AreEqual(2, _exchanges);
        Assert.AreEqual("1", first.NextPage);
        RejectCurrentServiceAtRoot();
        await drive.CheckRootAsync(default);
        Assert.AreEqual(3, _exchanges);

        var before = _requests;
        var forged = new CloudGallerySuggestion(suggestion.Category, suggestion.Title, suggestion.Count);
        await Assert.ThrowsExactlyAsync<CloudItemAccessException>(() =>
            drive.ListGallerySearchAsync(forged, first, default));
        await Assert.ThrowsExactlyAsync<CloudItemAccessException>(() =>
            drive.ListGallerySearchAsync(suggestion, first with { }, default));
        Assert.AreEqual(before, _requests);
        _routes["/gallery/user/image/list"] = request =>
        {
            Assert.AreEqual("1", HttpUtility.ParseQueryString(request.RequestUri!.Query)["pos"]);
            Assert.AreEqual($"userId={Account}; serviceToken=offline-service{_exchanges}", Cookie(request));
            return Data(new { galleries = Array.Empty<object>(), isLastPage = true });
        };
        var last = await drive.ListGallerySearchAsync(suggestion, first, default);
        Assert.IsNull(last.NextPage);
        Assert.AreEqual(before + 1, _requests);
    }

    [TestMethod]
    [DataRow("scan")]
    [DataRow("restore")]
    [DataRow("restoreAndRenew")]
    [DataRow("signOut")]
    [DataRow("switchAccount")]
    public async Task GallerySearchRejectsPreviousAuthorizationAndForgedObjects(string change)
    {
        await using var drive = new XiaomiCloudDrive(_directory.FullName, new GalleryAccountHttp(this));
        await drive.SignInAsync(DisplayAsync, default);
        var row = new { id = FileItem.Id, type = "image", fileName = "照片.png", size = Png.Length };
        var suggestion = await GallerySearchSuggestionAsync(drive, row, more: true);
        var page = await drive.ListGallerySearchAsync(suggestion, null, default);
        Assert.AreEqual("1", page.NextPage);
        var forged = new CloudGallerySuggestion(suggestion.Category, suggestion.Title, suggestion.Count);
        await RejectAsync(forged, null);
        await RejectAsync(suggestion, page with { });

        switch (change)
        {
            case "scan":
                Assert.AreEqual(Account, await drive.SignInAsync(DisplayAsync, default));
                break;
            case "restore":
                Assert.AreEqual(Account, await drive.RestoreAsync(default));
                break;
            case "restoreAndRenew":
                RejectCurrentServiceAtRoot();
                Assert.AreEqual(Account, await drive.RestoreAsync(default));
                Assert.AreEqual(2, _exchanges);
                break;
            case "signOut":
                await drive.SignOutAsync(default);
                Assert.AreEqual(Account, await drive.SignInAsync(DisplayAsync, default));
                break;
            case "switchAccount":
                _routes[Poll] = _ => Json(new
                {
                    code = 0, securityStatus = 0, userId = OtherGalleryAccount, location = Callback
                });
                _routes["/sts"] = _ => Exchange(OtherGalleryAccount);
                Assert.AreEqual(OtherGalleryAccount, await drive.SignInAsync(DisplayAsync, default));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }
        await RejectAsync(suggestion, null);
        await RejectAsync(suggestion, page);

        async Task RejectAsync(CloudGallerySuggestion candidate, CloudServicePage? previous)
        {
            var before = _requests;
            await Assert.ThrowsExactlyAsync<CloudItemAccessException>(() =>
                drive.ListGallerySearchAsync(candidate, previous, default));
            Assert.AreEqual(before, _requests);
        }
    }

    private void RejectCurrentServiceAtRoot()
    {
        var expired = $"userId={Account}; serviceToken=offline-service{_exchanges}";
        _routes[Children] = request => Cookie(request) == expired ? Json(new { code = 401 }) : Empty();
    }

    private const string OtherGalleryAccount = "92";

    // 通用离线处理器固定校验原账号。换号时仅替换新账号的根目录核验。
    private sealed class GalleryAccountHttp(XiaomiDriveTests test) : DelegatingHandler(new OfflineHttp(test))
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.RequestUri!.AbsolutePath == Children &&
                Cookie(request).StartsWith($"userId={OtherGalleryAccount}; ", StringComparison.Ordinal))
                return Task.FromResult(Empty());
            return base.SendAsync(request, token);
        }
    }

    private async Task<CloudGallerySuggestion> GallerySearchSuggestionAsync(XiaomiCloudDrive drive, object row,
        bool more = false)
    {
        _routes["/gallery/user/search"] = _ => Data(new
        {
            sections = new[]
            {
                new
                {
                    type = "location",
                    items = new[] { new { title = "海边", url = "https://gallery.i.mi.com/result?query=offline-query" } }
                }
            }
        });
        _routes["/gallery/user/result"] = request =>
        {
            Assert.AreEqual("offline-query", HttpUtility.ParseQueryString(request.RequestUri!.Query)["query"]);
            Assert.AreEqual($"userId={Account}; serviceToken=offline-service{_exchanges}", Cookie(request));
            return Data(new
            {
                sections = new[] { new { type = "imageList", dataUrl = "/gallery/user/image/list?query=offline-query" } }
            });
        };
        _routes["/gallery/user/image/list"] = request =>
        {
            Assert.AreEqual("0", HttpUtility.ParseQueryString(request.RequestUri!.Query)["pos"]);
            Assert.AreEqual($"userId={Account}; serviceToken=offline-service{_exchanges}", Cookie(request));
            return Data(new { galleries = new[] { row }, isLastPage = !more, nextPos = 1 });
        };
        return (await drive.GetGallerySuggestionsAsync("海边", default)).Items.Single();
    }
}
