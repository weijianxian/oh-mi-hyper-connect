using System.Net;
using System.Text.Json;
using System.Web;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Tests;

public sealed partial class XiaomiDriveTests
{
    private const string GalleryAlbums = "/gallery/user/album/list";
    private const string GalleryMedia = "/gallery/user/galleries";
    private const string GalleryStorage = "/gallery/storage";
    private const string GalleryLink = "https://files.xiaomi.net/kss_web/rd?i=offline-link";
    private const string GallerySmall = "https://image.mi-img.com/small?w=270&h=270&sig=offline-small";
    private const string GalleryLarge = "https://image.mi-img.com/large?w=1080&h=1080&sig=offline-large";

    private async Task<CloudServiceItem> LoadGalleryItemAsync(XiaomiCloudDrive drive, string type = "image",
        string thumbnail = GallerySmall)
    {
        _routes[GalleryMedia] = _ => Data(new
        {
            galleries = new[] { new
            {
                id = FileItem.Id, groupId = "1", fileName = type == "video" ? "录像.mp4" : "照片.jpg",
                type, size = Content.Length, sha1 = FileItem.Sha1, status = "custom",
                thumbnailInfo = new { isUrl = true, data = thumbnail },
                bigThumbnailInfo = new { isUrl = true, data = GalleryLarge }
            } },
            isLastPage = true
        });
        return (await drive.ListGalleryAsync(false, null, null, default)).Items.Single();
    }

    [TestMethod]
    public async Task GalleryAlbumPageFiltersPrivateAlbumsAndLoadsCoversOnlyOnDemand()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[GalleryAlbums] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.AreEqual("0", query["pageNum"]);
            Assert.AreEqual("30", query["pageSize"]);
            Assert.AreEqual("false", query["isShared"]);
            Assert.AreEqual("1", query["numOfThumbnails"]);
            return Data(new { albums = new object[]
            {
                new { albumId = 1, name = "相机", mediaCount = 4, lastUpdateTime = 1700000000000L,
                    thumbnails = new[] { new { url = GallerySmall, orientation = 0 } } },
                new { id = "2", fileName = "截屏", mediaCount = 0 },
                new { albumId = 1000, status = "custom", mediaCount = 8 },
                new { id = "3", showStatus = "HIDDEN" },
                new { id = "4", storage = new { encryptInfo = true } },
                new { id = "5", storage = new { privacyStatus = "PRIVATE" } },
                new { status = "deleted" }
            }, isLastPage = false });
        };
        var before = _requests;
        var page = await drive.ListGalleryAsync(true, null, null, default);
        Assert.AreEqual(before + 1, _requests);
        Assert.AreEqual("1", page.NextPage);
        Assert.AreEqual(4, page.ProtectedCount);
        Assert.HasCount(2, page.Items);
        Assert.AreEqual(new CloudServiceItem("1", "相机", DateTimeOffset.FromUnixTimeMilliseconds(1700000000000L),
            Description: "4 项"), page.Items[0]);
        Assert.DoesNotContain("offline-small", page.Items[0].ToString());
        Assert.IsNull(await drive.GetThumbnailAsync(page.Items[1], false, default));
        _routes["/small"] = _ => new() { Content = new ByteArrayContent(Png) };
        CollectionAssert.AreEqual(Png, await drive.GetThumbnailAsync(page.Items[0], false, default));
    }

    [TestMethod]
    public async Task GalleryRespectsPrivacyFlagsOnAlbumsItemsCoversAndOriginals()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[GalleryAlbums] = _ => Data(new { albums = new object[]
        {
            new { id = 1000 }, new { id = 4, isHidden = 1 }, new { id = 5, isPrivate = true },
            new { id = 6, storage = new { secret = "1" } },
            new { id = 7, name = "相册", thumbnails = new[] { new { isSecret = true, url = GallerySmall } } }
        }, isLastPage = true });
        var albums = await drive.ListGalleryAsync(true, null, null, default);
        Assert.AreEqual(4, albums.ProtectedCount);
        Assert.IsNull(await drive.GetThumbnailAsync(albums.Items.Single(), false, default));

        _routes[GalleryMedia] = _ => Data(new { galleries = new object[]
        {
            new { groupId = 1000 }, new { hidden = true }, new { isSecret = "1" },
            new { id = 1000, groupId = 7, type = "image", fileName = "照片.jpg", isPrivate = false,
                size = Content.Length, sha1 = FileItem.Sha1, sortTime = 0, dateTaken = 1234,
                thumbnailInfo = new { hidden = true, data = GallerySmall } }
        }, isLastPage = true });
        var media = await drive.ListGalleryAsync(false, "7", null, default);
        Assert.AreEqual(3, media.ProtectedCount);
        var item = media.Items.Single();
        Assert.AreEqual("1000", item.Id);
        Assert.AreEqual(1234L, item.Modified?.ToUnixTimeMilliseconds());
        Assert.IsNull(await drive.GetThumbnailAsync(item, false, default));
        _routes[GalleryStorage] = _ => Data(new { isPrivate = true, url = GalleryLink });
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.DownloadGalleryAsync(item, Stream.Null, default));
    }

    [TestMethod]
    public async Task GalleryOverviewAndAlbumUseZeroBasedPagesAndAcceptAnOmittedEmptyLastPage()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[GalleryMedia] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.AreEqual("30", query["pageSize"]);
            Assert.IsNull(query["startDate"]);
            Assert.IsNull(query["endDate"]);
            if (query["albumId"] == "1")
            {
                Assert.AreEqual("0", query["pageNum"]);
                return Data(new { galleries = new[] { new { id = "9", groupId = "1", type = "image",
                    fileName = "相片.jpg", size = "123", dateTaken = 1700000000000L } }, isLastPage = true });
            }
            Assert.IsNull(query["albumId"]);
            Assert.IsNull(query["onlyVideo"]);
            if (query["pageNum"] == "1") return Data(new { isLastPage = true });
            Assert.AreEqual("0", query["pageNum"]);
            return Data(new { galleries = new object[]
            {
                new { id = 9007199254740993L, groupId = 2, type = "video", fileName = "原片.mp4",
                    size = 3100000000L, sortTime = 1700000000000L, sha1 = FileItem.Sha1 },
                new { groupId = "1000", status = "custom" }, new { privacyStatus = "PRIVATE" },
                new { e2eeStatus = "open" }, new { status = "purged" }, new { status = "temp" }
            }, isLastPage = false });
        };
        var first = await drive.ListGalleryAsync(false, null, null, default);
        Assert.AreEqual(3, first.ProtectedCount);
        Assert.AreEqual("1", first.NextPage);
        Assert.AreEqual(new CloudServiceItem("9007199254740993", "原片.mp4",
            DateTimeOffset.FromUnixTimeMilliseconds(1700000000000L), 3100000000L, FileItem.Sha1, IsVideo: true)
            {
                TakenAt = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000L)
            }, first.Items.Single());
        var last = await drive.ListGalleryAsync(false, null, first.NextPage, default);
        Assert.IsNull(last.NextPage);
        Assert.IsEmpty(last.Items);
        var album = await drive.ListGalleryAsync(false, "1", null, default);
        var photo = album.Items.Single();
        Assert.IsFalse(photo.IsVideo);
        Assert.AreEqual(first.Items[0].Modified, photo.Modified);
        Assert.AreEqual(first.Items[0].TakenAt, photo.TakenAt);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadGalleryAsync(photo, Stream.Null, default));

        _routes[GalleryMedia] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.IsNull(query["albumId"]);
            Assert.AreEqual("true", query["onlyVideo"]);
            return Data(new { isLastPage = true });
        };
        Assert.IsEmpty((await drive.ListGalleryAsync(false, "videos", null, default)).Items);
    }

    [TestMethod]
    public async Task GalleryProtectsAlbumAndPageBoundariesEvenWhenNoRowsAreVisible()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var before = _requests;
        foreach (var id in new[] { "1000", "001000" })
            await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.ListGalleryAsync(false, id, null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            drive.ListGalleryAsync(false, "1&albumId=1000", null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListGalleryAsync(true, null, "-1", default));
        Assert.AreEqual(before, _requests);
        _routes[GalleryMedia] = _ => Data(new { galleries = new[] { new { encryptInfo = true } },
            isLastPage = false });
        var page = await drive.ListGalleryAsync(false, null, "3", default);
        Assert.IsEmpty(page.Items);
        Assert.AreEqual(1, page.ProtectedCount);
        Assert.AreEqual("4", page.NextPage);
        _routes[GalleryMedia] = _ => Data(new { isLastPage = false });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListGalleryAsync(false, null, "4", default));
        _routes[GalleryMedia] = _ => Data(new { galleries = new[] { new { e2eeStatus = "unknown" } },
            isLastPage = true });
        await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.ListGalleryAsync(false, null, null, default));
    }

    [TestMethod]
    public async Task GalleryPreviewsUseExactSignedUrlsAndOnlyTheOriginalItemInTheCurrentLogin()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var item = await LoadGalleryItemAsync(drive);
        _routes["/small"] = request =>
        {
            Assert.AreEqual(GallerySmall, request.RequestUri!.AbsoluteUri);
            return new() { Content = new ByteArrayContent(Png) };
        };
        _routes["/large"] = request =>
        {
            Assert.AreEqual(GalleryLarge, request.RequestUri!.AbsoluteUri);
            return new() { Content = new ByteArrayContent(Png) };
        };
        CollectionAssert.AreEqual(Png, await drive.GetThumbnailAsync(item, false, default));
        CollectionAssert.AreEqual(Png, await drive.GetThumbnailAsync(item, true, default));
        Assert.DoesNotContain("offline-", JsonSerializer.Serialize(item));
        Assert.IsNull(await drive.GetThumbnailAsync(item with { }, true, default));
        await drive.SignOutAsync(default);
        await drive.SignInAsync(DisplayAsync, default);
        var before = _requests;
        Assert.IsNull(await drive.GetThumbnailAsync(item, false, default));
        await Assert.ThrowsAsync<CloudItemAccessException>(() =>
            drive.DownloadGalleryAsync(item, Stream.Null, default));
        Assert.AreEqual(before, _requests);
    }

    [TestMethod]
    [DataRow("image")]
    [DataRow("video")]
    public async Task GalleryOriginalUsesCookieFreeJsonpAndFormPostAndChecksTheListedHash(string type)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var item = await LoadGalleryItemAsync(drive, type);
        const string meta = "offline +/=&%";
        _routes[GalleryStorage] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.AreEqual(FileItem.Id, query["id"]);
            Assert.AreEqual("download", query["callBack"]);
            return Data(new { url = GalleryLink });
        };
        _routes["/kss_web/rd"] = request =>
        {
            Assert.AreEqual(GalleryLink, request.RequestUri!.AbsoluteUri);
            Assert.AreEqual(HttpMethod.Get, request.Method);
            var payload = JsonSerializer.Serialize(new { meta, url = Download });
            return new() { Content = new StringContent($"download({payload});\r\n") };
        };
        _routes["/object"] = request =>
        {
            Assert.AreEqual(Download, request.RequestUri!.AbsoluteUri);
            Assert.AreEqual(HttpMethod.Post, request.Method);
            using var reader = new StreamReader(request.Content!.ReadAsStream());
            var form = HttpUtility.ParseQueryString(reader.ReadToEnd());
            Assert.AreEqual(1, form.Count);
            Assert.AreEqual(meta, form["meta"]);
            return new() { Content = new ByteArrayContent(Content) };
        };
        using var output = new MemoryStream();
        await drive.DownloadGalleryAsync(item, output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
        Assert.IsTrue(output.CanWrite);
        _routes["/object"] = _ => new() { Content = new ByteArrayContent(new byte[Content.Length]) };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadGalleryAsync(item, Stream.Null, default));
    }

    [TestMethod]
    public async Task GalleryRejectsUnexpectedJsonpOrProtectedMetadataBeforePost()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var item = await LoadGalleryItemAsync(drive);
        _routes["/object"] = _ => throw new AssertFailedException("未通过校验的清单不能提交表单。");
        _routes[GalleryStorage] = _ => Data(new { url = GalleryLink, groupId = "1000" });
        await Assert.ThrowsAsync<CloudItemAccessException>(() =>
            drive.DownloadGalleryAsync(item, Stream.Null, default));
        _routes[GalleryStorage] = _ => Data(new { url = GalleryLink, id = "9002" });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadGalleryAsync(item, Stream.Null, default));
        _routes[GalleryStorage] = _ => Data(new { url = GalleryLink });
        var payload = JsonSerializer.Serialize(new { meta = "offline-meta", url = Download });
        string[] invalid =
        [
            $"other({payload})", $"download({payload});extra()", $"download({payload})({payload})",
            $"download({payload},{payload})", "download([])", "download({})",
            $"download({{\"url\":\"{Download}\",\"meta\":7}})",
            $"download({{\"url\":\"{Download}\",\"meta\":\"a\",\"meta\":\"b\"}})"
        ];
        foreach (var body in invalid)
        {
            _routes["/kss_web/rd"] = _ => new() { Content = new StringContent(body) };
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                drive.DownloadGalleryAsync(item, Stream.Null, default));
            Assert.DoesNotContain("offline-", error.ToString());
        }
    }

    [TestMethod]
    [DataRow("http://files.xiaomi.net/object")]
    [DataRow("https://image.mi-img.com.invalid/object")]
    [DataRow("https://account.xiaomi.com/object")]
    [DataRow("https://i.mi.com/object")]
    public async Task GalleryValidatesThumbnailRedirectCallbackAndFormDestinations(string address)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var item = await LoadGalleryItemAsync(drive, thumbnail: address);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.GetThumbnailAsync(item, false, default));
        _routes["/large"] = _ => Redirect(address);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.GetThumbnailAsync(item, true, default));
        _routes[GalleryStorage] = _ => Data(new { url = address });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadGalleryAsync(item, Stream.Null, default));
        _routes[GalleryStorage] = _ => Data(new { url = GalleryLink });
        var payload = JsonSerializer.Serialize(new { url = address, meta = "offline-meta" });
        _routes["/kss_web/rd"] = _ => new() { Content = new StringContent($"download({payload})") };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadGalleryAsync(item, Stream.Null, default));
    }

    [TestMethod]
    public async Task GalleryResponseLimitsAndAuthorizationFailuresDoNotInvalidateTheDrive()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var item = await LoadGalleryItemAsync(drive);
        _routes["/small"] = _ => new()
        {
            Content = new ByteArrayContent(Png) { Headers = { ContentLength = 16 * 1024 * 1024 } }
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.GetThumbnailAsync(item, false, default));
        _routes["/large"] = _ => new(HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.GetThumbnailAsync(item, true, default));
        _routes[GalleryStorage] = _ => Data(new { url = GalleryLink });
        _routes["/kss_web/rd"] = _ => new(HttpStatusCode.Unauthorized);
        await Assert.ThrowsAsync<CloudItemAccessException>(() =>
            drive.DownloadGalleryAsync(item, Stream.Null, default));
        _routes[GalleryStorage] = _ => Json(new { code = 403 });
        await Assert.ThrowsAsync<CloudItemAccessException>(() =>
            drive.DownloadGalleryAsync(item, Stream.Null, default));
        _routes[GalleryMedia] = _ => new(HttpStatusCode.Unauthorized);
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.ListGalleryAsync(false, null, null, default));
        Assert.IsEmpty((await drive.ListAsync(null, default)).Items);
        Assert.AreEqual(1, _exchanges);
        Assert.IsTrue(File.Exists(SessionPath));
    }

    [TestMethod]
    public async Task GalleryRenewsWhenTheRootAlsoRefusesAccessAndSignOutDrainsTheOriginal()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var item = await LoadGalleryItemAsync(drive);
        _routes[Children] = request => Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? Json(new { code = 401 }) : Empty();
        _routes[GalleryStorage] = request => Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? new(HttpStatusCode.Forbidden) : Data(new { url = GalleryLink });
        var payload = JsonSerializer.Serialize(new { meta = "offline-meta", url = Download });
        _routes["/kss_web/rd"] = _ => new() { Content = new StringContent($"download({payload})") };
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _routes["/object"] = _ => new() { Content = new StreamContent(new WaitingStream(reading)) };
        using var output = new MemoryStream();
        var download = drive.DownloadGalleryAsync(item, output, default);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(2, _exchanges);
        await drive.SignOutAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<OperationCanceledException>(() => download);
        Assert.IsTrue(output.CanWrite);
        Assert.AreEqual(0L, output.Length);
    }
}
