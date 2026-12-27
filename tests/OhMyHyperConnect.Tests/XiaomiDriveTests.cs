using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed partial class XiaomiDriveTests : IDisposable
{
    private const string Login = "/pass/serviceLogin";
    private const string Qr = "/longPolling/loginUrl";
    private const string Poll = "/lp/s";
    private const string AccountProtection = "/mic/keybag/v1/getEncInfo";
    private const string KeybagPush = "/mic/keybag/v1/keybagCaptchaPush";
    private const string KeybagVerify = "/mic/keybag/v1/getAppkeyTokenByCaptcha";
    private const string KeybagHistory = "/mic/keybag/v1/getAppkeyByToken";
    private const string Children = "/drive/v2/user/folders/children";
    private const string Detail = "/drive/v2/user/files/9001";
    private const string OtherDetail = "/drive/v2/user/files/9002";
    private const string Manifest = "/drive/v2/user/files/download";
    private const string Download = "https://files.xiaomi.net/object?sig=offline-signature";
    private const string Account = "8123456789012345";
    private const string Callback = "https://i.mi.com/sts?sign=offline-sign";
    private const string Entry = "https://account.xiaomi.com/pass/serviceLogin?sid=i.mi.com" +
        "&callback=https%3A%2F%2Fi.mi.com%2Fsts%3Fsign%3Doffline-sign";
    private const string ImageUrl = "https://account.xiaomi.com/pass/qr/login?ticket=offline-ticket";
    private const string PollUrl = "https://c3.lp.account.xiaomi.com/lp/s?k=offline-ticket";
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
    private static readonly byte[] Content = [0, 255, 13, 10, 0, 0x80, 1, 2, 3];
    private static readonly CloudItem FileItem = new("9001", "样本.bin", false, Content.Length,
        Convert.ToHexStringLower(SHA1.HashData(Content)), null, "31");

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("OhMyHyperConnect-drive-");
    private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = [];
    private string SessionPath => Path.Combine(_directory.FullName, "session.dpapi");
    private int _displayed;
    private int _exchanges;
    private int _requests;

    private XiaomiCloudDrive CreateDrive() => new(_directory.FullName, new OfflineHttp(this));

    private Task DisplayAsync(ReadOnlyMemory<byte> picture)
    {
        CollectionAssert.AreEqual(Png, picture.ToArray());
        _displayed++;
        return Task.CompletedTask;
    }

    [TestMethod]
    public async Task OwnQrAndProtectedSessionRestoreWithoutAnotherScanAndSignOutOnlyDeletesSession()
    {
        await using (var first = CreateDrive())
        {
            Assert.IsNull(await first.RestoreAsync(default));
            Assert.AreEqual(0, _requests);
            Assert.AreEqual(Account, await first.SignInAsync(DisplayAsync, default));
        }

        var bytes = await File.ReadAllBytesAsync(SessionPath);
        Assert.AreEqual(-1, bytes.AsSpan().IndexOf("offline-service"u8));
        Assert.AreEqual(-1, bytes.AsSpan().IndexOf("offline-pass"u8));
        Assert.HasCount(1, _directory.GetFiles());
        var other = Path.Combine(_directory.FullName, "locations.dpapi");
        await File.WriteAllBytesAsync(other, [21]);
        await using var restored = CreateDrive();
        Assert.AreEqual(Account, await restored.RestoreAsync(default));
        Assert.AreEqual(1, _displayed);
        Assert.AreEqual(1, _exchanges);
        await restored.SignOutAsync(default);
        Assert.IsNull(await restored.RestoreAsync(default));
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => restored.ListAsync(null, default));
        Assert.IsTrue(File.Exists(other));
        Assert.IsFalse(File.Exists(SessionPath));
    }

    [TestMethod]
    public async Task MalformedCiphertextAndCookieInjectionAreRejectedBeforeHttp()
    {
        await using var drive = CreateDrive();
        await File.WriteAllBytesAsync(SessionPath, [1, 2, 3]);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.RestoreAsync(default));
        var file = new ProtectedCloudFile<XiaomiDriveSession>(
            _directory.FullName, "session.dpapi", "OhMyHyperConnect.Cloud.Xiaomi.v1"u8.ToArray(), 64 * 1024);
        await file.SaveAsync(new XiaomiDriveSession(Account, "bad; userId=other", null, null, null), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.RestoreAsync(default));
        Assert.AreEqual(0, _requests);
    }

    [TestMethod]
    public async Task UnverifiedLoginAndFailedReplacementKeepPreviousProtectedRecord()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var before = await File.ReadAllBytesAsync(SessionPath);
        _routes["/sts"] = _ => Exchange("999");
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.SignInAsync(DisplayAsync, default));
        _routes.Remove("/sts");
        using (File.OpenRead(SessionPath))
        {
            try
            {
                await drive.SignInAsync(DisplayAsync, default);
                Assert.Fail("文件被占用时替换应失败。");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(SessionPath));
        Assert.IsEmpty(_directory.GetFiles("*.tmp"));
        Assert.AreEqual(Account, await drive.RestoreAsync(default));
    }

    [TestMethod]
    public async Task SignOutCancelsPendingDisplayBeforePolling()
    {
        await using var drive = CreateDrive();
        var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var login = drive.SignInAsync(_ =>
        {
            displayed.SetResult();
            return waiting.Task;
        }, default);
        await displayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => drive.SignInAsync(DisplayAsync, default));
        await drive.SignOutAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        waiting.TrySetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => login);
        Assert.AreEqual(4, _requests);
        Assert.IsEmpty(_directory.GetFiles());
    }

    [TestMethod]
    public async Task SignInRestoreAndRenewVerifyDriveAccessIndependentlyOfAccountProtection()
    {
        await using var drive = CreateDrive();
        var accountChecks = 0;
        _routes[AccountProtection] = _ =>
        {
            accountChecks++;
            return Data(new { e2eeStatus = "open" });
        };
        var checks = 0;
        _routes[Children] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.AreEqual("0", query["parentId"]);
            Assert.AreEqual("1", query["limit"]);
            if (++checks == 3) return Json(new { code = 401 });
            return Data(new { records = new[] { new { id = "1", encryptInfo = true } }, hasMore = false });
        };
        Assert.AreEqual(Account, await drive.SignInAsync(DisplayAsync, default));
        Assert.AreEqual(Account, await drive.RestoreAsync(default));
        Assert.AreEqual(Account, await drive.RestoreAsync(default));
        Assert.AreEqual(4, checks);
        Assert.AreEqual(0, accountChecks);
        Assert.AreEqual(2, _exchanges);
        Assert.AreEqual(1, _displayed);
    }

    [TestMethod]
    [DataRow("open", false)]
    [DataRow("unrecognized", true)]
    [DataRow(null, true)]
    public async Task UnknownOrProtectedDriveRootCannotPublishSession(string? mode, bool unconfirmed)
    {
        await using var drive = CreateDrive();
        _routes[Children] = _ => Data(new { e2eeStatus = mode, records = Array.Empty<object>() });
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.SignInAsync(DisplayAsync, default));
        Assert.AreEqual(unconfirmed, error.IsUnconfirmed);
        Assert.IsTrue(error.IsRoot);
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.ListAsync(null, default));
        Assert.IsEmpty(_directory.GetFiles());
    }

    [TestMethod]
    public async Task UnconfirmedDriveStatusCanBeRetriedWithoutAnotherScan()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = _ => Data(new { e2eeStatus = 9 });
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.RestoreAsync(default));
        Assert.IsTrue(error.IsUnconfirmed);
        Assert.IsTrue(File.Exists(SessionPath));
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.ListAsync(null, default));
        _routes.Remove(Children);
        Assert.AreEqual(Account, await drive.RestoreAsync(default));
        Assert.AreEqual(1, _displayed);
    }

    [TestMethod]
    public async Task ValidAccountGrantRequiresAnAuthorizedReadableDriveListing()
    {
        await using var drive = CreateDrive();
        _routes[Children] = _ => Json(new { code = 403 });
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.SignInAsync(DisplayAsync, default));
        _routes[Children] = _ => Data(new { userId = "123", records = Array.Empty<object>() });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.SignInAsync(DisplayAsync, default));
        _routes[Children] = _ => Data(new { hasMore = false });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.SignInAsync(DisplayAsync, default));
        _routes[Children] = _ => Data(new { records = new[] { 3 } });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.SignInAsync(DisplayAsync, default));
        _routes[Children] = _ => Data(new { encryptInfo = true });
        await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.SignInAsync(DisplayAsync, default));
        Assert.IsFalse(File.Exists(SessionPath));
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.ListAsync(null, default));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RestoreDropsCachedAndInMemorySessionWhenEncryptionChanges(bool renewFirst)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = request => renewFirst && Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? Json(new { code = 401 }) : Data(new { e2eeStatus = "open" });
        await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.RestoreAsync(default));
        Assert.AreEqual(renewFirst ? 2 : 1, _exchanges);
        Assert.IsFalse(File.Exists(SessionPath));
        var requests = _requests;
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.ListAsync(null, default));
        Assert.IsNull(await drive.RestoreAsync(default));
        Assert.AreEqual(requests, _requests);
    }

    [TestMethod]
    public async Task LoginRequiresCloudServiceQrPairAndVerifiedGrant()
    {
        await using var drive = CreateDrive();
        _routes["/api/user/login"] = _ => Data(new { loginUrl = Entry.Replace("sid=i.mi.com", "sid=miconnect") });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.SignInAsync(DisplayAsync, default));
        _routes.Clear();
        _routes[Qr] = _ => Json(new { code = 0, qr = ImageUrl, lp = PollUrl + "2", timeout = 40 });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.SignInAsync(DisplayAsync, default));
        _routes[Qr] = _ => Json(new { code = 0, qr = ImageUrl,
            lp = PollUrl.Replace("xiaomi.com", "xiaomi.com.invalid"), timeout = 40 });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.SignInAsync(DisplayAsync, default));
        Assert.AreEqual(0, _displayed);
        _routes.Clear();
        _routes[Poll] = _ => Json(new { code = 0, securityStatus = 1, userId = Account, location = Callback });
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.SignInAsync(DisplayAsync, default));
        _routes[Poll] = _ => Json(new { code = 70031 });
        await Assert.ThrowsAsync<TimeoutException>(() => drive.SignInAsync(DisplayAsync, default));
        _routes[Poll] = _ => Json(new { code = 0, securityStatus = 0, userId = Account,
            location = "https://i.mi.com@attacker.invalid/sts?ticket=offline-secret" });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => drive.SignInAsync(DisplayAsync, default));
        Assert.DoesNotContain("offline-secret", error.ToString());
        Assert.AreEqual(0, _exchanges);
        Assert.IsEmpty(_directory.GetFiles());
    }

    [TestMethod]
    public async Task RenewalIsBoundToTheOriginalAccountAndOnlyExchangesOnce()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = request => Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Empty();
        await Task.WhenAll(drive.ListAsync(null, default), drive.ListAsync("12", default));
        Assert.AreEqual(2, _exchanges);
        Assert.AreEqual(1, _displayed);
        _routes[Children] = _ => Json(new { R = 401 });
        _routes[Login] = _ => Json(new { code = 0, securityStatus = 0, userId = "92", location = Callback });
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.RestoreAsync(default));
        Assert.AreEqual(2, _exchanges);
        Assert.IsFalse(File.Exists(SessionPath));
    }

    [TestMethod]
    public async Task ExpiredServiceRestoresThroughSavedGrantAndStopsOnServerChallenge()
    {
        await using (var first = CreateDrive())
            await first.SignInAsync(DisplayAsync, default);
        await using var drive = CreateDrive();
        _routes[Children] = request => Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? Json(new { code = 401 }) : Empty();
        Assert.AreEqual(Account, await drive.RestoreAsync(default));
        Assert.AreEqual(2, _exchanges);
        _routes[Children] = _ => Redirect("https://account.xiaomi.com/pass/login");
        _routes[Login] = _ => Json(new { code = 70016, securityStatus = 0, userId = Account, location = Callback });
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.ListAsync(null, default));
        Assert.IsNull(await drive.RestoreAsync(default));
        Assert.AreEqual(2, _exchanges);
    }

    [TestMethod]
    public async Task RejectedFileDetailsAfterRenewalExpireTheSessionWithoutAnotherExchange()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Detail] = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        using var destination = new MemoryStream();
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() =>
            drive.DownloadAsync(FileItem, destination, default));
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.ListAsync(null, default));
        Assert.AreEqual(2, _exchanges);
        Assert.AreEqual(0L, destination.Length);
        Assert.IsFalse(File.Exists(SessionPath));
    }

    [TestMethod]
    public async Task SessionOnlyPassCookieDoesNotBecomeAPersistentGrant()
    {
        await using var drive = CreateDrive();
        _routes[Poll] = _ => Grant(persistent: false);
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);
        _routes[Login] = _ => throw new AssertFailedException("不应使用临时授权申请续期。");
        await Assert.ThrowsAsync<CloudLoginRequiredException>(() => drive.ListAsync(null, default));
        Assert.IsFalse(File.Exists(SessionPath));
    }

    [TestMethod]
    [DataRow("http")]
    [DataRow("code")]
    [DataRow("R")]
    public async Task ItemDenialRechecksRootAndPreservesReadableFiles(string source)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var checks = 0;
        HttpResponseMessage Denied() => source switch
        {
            "http" => new(HttpStatusCode.Forbidden),
            "R" => Json(new { R = "403" }),
            _ => Json(new { code = 403 })
        };
        _routes[Children] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            if (query["parentId"] == "12") return Denied();
            Assert.AreEqual("0", query["parentId"]);
            if (query["limit"] == "1")
            {
                checks++;
                return Empty();
            }
            return Data(new { records = new object[]
            {
                new { id = "9002", type = "doc", size = 8, name = "受限" },
                new { id = FileItem.Id, type = "doc", size = FileItem.Size, name = FileItem.Name,
                    sha1 = FileItem.Sha1, revision = FileItem.Revision }
            }, hasMore = false });
        };
        _routes[OtherDetail] = _ => Denied();
        var listing = await drive.ListAsync(null, default);
        Assert.AreEqual(1, listing.ProtectedCount);
        Assert.AreEqual(FileItem, listing.Items.Single());
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.ListAsync("12", default));
        using var output = new MemoryStream();
        _routes[Manifest] = _ => Denied();
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.DownloadAsync(FileItem, output, default));
        Assert.AreEqual(0L, output.Length);
        Assert.AreEqual(3, checks);
        Assert.AreEqual(1, _exchanges);
        Assert.IsTrue(File.Exists(SessionPath));
        _routes.Remove(Manifest);
        _routes["/object"] = _ => new() { Content = new ByteArrayContent(Content) };
        await drive.DownloadAsync(FileItem, output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
    }

    [TestMethod]
    public async Task RootProtectionDuringAFileDenialCannotBecomeAOneFileRestriction()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = request => HttpUtility.ParseQueryString(request.RequestUri!.Query)["limit"] == "1"
            ? Data(new { e2eeStatus = "open" })
            : Data(new { records = new[] { new { id = FileItem.Id, type = "doc", name = FileItem.Name,
                size = FileItem.Size } }, hasMore = false });
        _routes[Detail] = _ => Json(new { code = 403 });
        var listing = await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.ListAsync(null, default));
        Assert.IsTrue(listing.IsRoot);
        var download = await Assert.ThrowsAsync<CloudEncryptionException>(() =>
            drive.DownloadAsync(FileItem, Stream.Null, default));
        Assert.IsTrue(download.IsRoot);
        Assert.IsFalse(download.IsUnconfirmed);
        Assert.AreEqual(1, _exchanges);
    }

    [TestMethod]
    public async Task RecheckUsesOneRootRecordAndCanRetryAnInterruptedRenewal()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var blocked = true;
        _routes[Children] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.AreEqual("0", query["parentId"]);
            Assert.AreEqual("1", query["limit"]);
            if (Cookie(request).Contains("offline-service1", StringComparison.Ordinal))
                return Json(new { code = 401 });
            return blocked ? Data(new { e2eeStatus = "open" }) : Empty();
        };
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.CheckRootAsync(default));
        Assert.IsTrue(error.IsRoot);
        Assert.AreEqual(2, _exchanges);
        blocked = false;
        await drive.CheckRootAsync(default);
        Assert.AreEqual(3, _exchanges);
        Assert.AreEqual(1, _displayed);
    }

    [TestMethod]
    public async Task ForbiddenItemAndRootRenewOnceAndRecheckTheOriginalItem()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = request => Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? Json(new { code = 403 }) : Empty();
        _routes[Detail] = request => Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) : Metadata(Download);
        _routes["/object"] = _ => new() { Content = new ByteArrayContent(Content) };
        using var output = new MemoryStream();
        await drive.DownloadAsync(FileItem, output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
        Assert.AreEqual(2, _exchanges);
        Assert.AreEqual(1, _displayed);
    }

    [TestMethod]
    public async Task ListReadsEveryPageWithoutLosingIdsOrReturningPrivateRecords()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.AreEqual("0", query["parentId"]);
            return query["pageNo"] switch
            {
                "1" => Data(new { records = new object[]
                {
                    new { id = 9007199254740993L, parentId = 0, name = "目录", type = "folder" },
                    new { id = "41", privacyStatus = "PRIVATE" }
                }, hasMore = "1", allCount = "3" }),
                "2" => Data(new { records = new[] { new { id = "9001", name = FileItem.Name,
                    type = "other", size = "9", parentId = "0", sha1 = FileItem.Sha1, localModifyTime = 0,
                    modifyTime = 1700000000000L, revision = 31 } }, hasMore = false, allCount = 3 }),
                _ => throw new AssertFailedException("目录翻页未结束。")
            };
        };
        var items = (await drive.ListAsync(null, default)).Items;
        Assert.HasCount(2, items);
        Assert.AreEqual("9007199254740993", items[0].Id);
        Assert.IsTrue(items[0].IsFolder);
        Assert.AreEqual(FileItem with { Modified = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000) }, items[1]);
        _routes[Children] = request =>
        {
            Assert.AreEqual(items[0].Id, HttpUtility.ParseQueryString(request.RequestUri!.Query)["parentId"]);
            return Empty();
        };
        Assert.IsEmpty((await drive.ListAsync(items[0].Id, default)).Items);
    }

    [TestMethod]
    public async Task ListCountsAllRowsButOnlyChecksVisibleIdsAcrossPages()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = request => HttpUtility.ParseQueryString(request.RequestUri!.Query)["pageNo"] switch
        {
            "1" => Data(new { records = new object[]
            {
                new { status = "DELETED" }, new { status = "purged" },
                new { privacyStatus = "PRIVATE" }, new { showStatus = "HIDDEN" },
                new { id = "10", privacyStatus = "hidden" }
            }, allCount = 6 }),
            "2" => Data(new { records = new[] { new { id = "10", type = "folder", name = "可见" } },
                hasMore = false, allCount = 6 }),
            _ => throw new AssertFailedException("隐藏行也应计入服务端分页总数。")
        };
        var listing = await drive.ListAsync(null, default);
        Assert.AreEqual(3, listing.ProtectedCount);
        Assert.AreEqual("10", listing.Items.Single().Id);
        _routes[Children] = _ => Data(new { records = new[] { new { name = "缺少标识", type = "folder" } },
            hasMore = false });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
    }

    [TestMethod]
    public async Task ListRestoresMissingHashesAfterSignOutWithoutRequestingContent()
    {
        await using var drive = CreateDrive();
        var details = 0;
        _routes[Children] = _ => Data(new { records = new object[]
        {
            new { id = "1", type = "folder", name = "目录" },
            new { id = "2", type = "other", name = "空文件", size = 0 },
            new { id = "9002", type = "other", name = "已有摘要", size = Content.Length, sha1 = FileItem.Sha1 },
            new { id = FileItem.Id, type = "other", name = FileItem.Name, size = Content.Length, revision = 31 }
        }, hasMore = false });
        _routes[Detail] = _ =>
        {
            details++;
            return Metadata(Download);
        };
        _routes["/object"] = _ => throw new AssertFailedException("读取目录时访问了下载链接。");
        _routes[Manifest] = _ => throw new AssertFailedException("读取目录时请求了下载清单。");
        await drive.SignInAsync(DisplayAsync, default);
        var first = (await drive.ListAsync(null, default)).Items;
        Assert.HasCount(4, first);
        Assert.AreEqual(FileItem, first[3]);
        Assert.AreEqual(1, details);
        await drive.SignOutAsync(default);
        await drive.SignInAsync(DisplayAsync, default);
        var second = (await drive.ListAsync(null, default)).Items;
        CollectionAssert.AreEqual(first.ToArray(), second.ToArray());
        Assert.AreEqual(2, details);
    }

    [TestMethod]
    public async Task MissingDetailHashOnlyPreventsThatFilesDownload()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = _ => Data(new { records = new object[]
        {
            new { id = "9002", type = "other", name = "缺少摘要", size = Content.Length, sha1 = "" },
            new { id = FileItem.Id, type = "other", name = FileItem.Name, size = Content.Length, revision = 31 }
        }, hasMore = false });
        _routes[OtherDetail] = _ => Data(new { id = "9002", size = Content.Length });
        _routes["/object"] = _ => new() { Content = new ByteArrayContent(Content) };
        var items = (await drive.ListAsync(null, default)).Items;
        Assert.HasCount(2, items);
        Assert.IsNull(items[0].Sha1);
        Assert.AreEqual(FileItem, items[1]);
        using var output = new MemoryStream();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadAsync(items[0], output, default));
        Assert.Contains("SHA-1", error.Message);
        Assert.AreEqual(0L, output.Length);
        await drive.DownloadAsync(items[1], output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
    }

    [TestMethod]
    [DataRow("id", "9002")]
    [DataRow("parentId", "42")]
    [DataRow("size", "10")]
    [DataRow("revision", "32")]
    [DataRow("type", "folder")]
    [DataRow("status", "deleted")]
    [DataRow("sha1", "invalid")]
    public async Task ListRejectsInconsistentFileDetails(string field, string value)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = _ => Data(new { records = new[] { new { id = FileItem.Id, type = "other",
            name = FileItem.Name, size = Content.Length, revision = 31 } }, hasMore = false });
        var detail = new Dictionary<string, object?>
        {
            ["id"] = FileItem.Id, ["size"] = Content.Length, ["revision"] = 31, ["sha1"] = FileItem.Sha1
        };
        detail[field] = value;
        _routes[Detail] = _ => Data(detail);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
    }

    [TestMethod]
    public async Task ListChecksEncryptionInFileDetailsAndStorageBeforeUsingHash()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = _ => Data(new { records = new[] { new { id = FileItem.Id, type = "other",
            name = FileItem.Name, size = Content.Length, revision = 31 } }, hasMore = false });
        _routes[Detail] = _ => Data(new { id = FileItem.Id, size = Content.Length, revision = 31,
            sha1 = FileItem.Sha1, encryptInfo = true });
        var protectedFile = await drive.ListAsync(null, default);
        Assert.IsEmpty(protectedFile.Items);
        Assert.AreEqual(1, protectedFile.ProtectedCount);
        _routes[Detail] = _ => Data(new { id = FileItem.Id, size = Content.Length, revision = 31,
            sha1 = FileItem.Sha1, storage = new { encryptInfo = true } });
        var protectedStorage = await drive.ListAsync(null, default);
        Assert.IsEmpty(protectedStorage.Items);
        Assert.AreEqual(1, protectedStorage.ProtectedCount);
        _routes[Detail] = _ => Data(new { id = FileItem.Id, privacyStatus = "private" });
        var privateFile = await drive.ListAsync(null, default);
        Assert.IsEmpty(privateFile.Items);
        Assert.AreEqual(1, privateFile.ProtectedCount);
    }

    [TestMethod]
    public async Task ProtectedEntriesCountTowardsPaginationAndReadableSiblingsRemainAvailable()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = request => HttpUtility.ParseQueryString(request.RequestUri!.Query)["pageNo"] switch
        {
            "1" => Data(new { records = new object[]
            {
                new { id = "a", type = "folder", encryptInfo = new { enabled = true } },
                new { id = "b", e2eeStatus = "open" },
                new { id = "c", storage = new { encryptInfo = true } },
                new { privacyStatus = "PRIVATE", encryptInfo = true }
            }, allCount = 6, hasMore = true }),
            "2" => Data(new { records = new object[]
            {
                new { id = "9002", type = "other", name = "详情受保护", size = 1 },
                new { id = FileItem.Id, type = "doc", name = FileItem.Name, size = FileItem.Size,
                    sha1 = FileItem.Sha1, revision = FileItem.Revision, e2eeStatus = "close", encryptInfo = false }
            }, allCount = 6, hasMore = false }),
            _ => throw new AssertFailedException("分页超过了目录边界。")
        };
        _routes[OtherDetail] = _ => Data(new { id = "9002", storage = new { e2eeStatus = "open" } });
        var listing = await drive.ListAsync(null, default);
        Assert.AreEqual(5, listing.ProtectedCount);
        Assert.AreEqual(FileItem, listing.Items.Single());

        _routes["/object"] = _ => new() { Content = new ByteArrayContent(Content) };
        using var output = new MemoryStream();
        await drive.DownloadAsync(listing.Items.Single(), output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
    }

    [TestMethod]
    public async Task ProtectedRowsCannotConcealIncompletePaginationOrUnknownStatus()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = _ => Data(new { records = new[] { new { id = "a", encryptInfo = true } },
            hasMore = false, allCount = 2 });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
        _routes[Children] = _ => Data(new { records = new object[]
        {
            new { id = "a", encryptInfo = true }, new { id = "a", type = "folder", name = "重复" }
        }, hasMore = false });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
        _routes[Children] = _ => Data(new { records = new[] { new { id = "a", e2eeStatus = "unknown" } },
            hasMore = false });
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.ListAsync(null, default));
        Assert.IsTrue(error.IsUnconfirmed);
    }

    [TestMethod]
    public async Task ContentProtectionIsRecheckedBeforeFollowingDownloadLink()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Detail] = _ => Data(new { id = FileItem.Id, size = FileItem.Size, sha1 = FileItem.Sha1,
            revision = FileItem.Revision, storage = new { downloadUrl = Download, encryptInfo = true } });
        _routes["/object"] = _ => throw new AssertFailedException("受保护内容不应发起下载。");
        using var output = new MemoryStream();
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.DownloadAsync(FileItem, output, default));
        Assert.IsFalse(error.IsRoot);
        Assert.AreEqual(0L, output.Length);
        Assert.IsEmpty((await drive.ListAsync(null, default)).Items);
        Assert.AreEqual(1, _exchanges);
    }

    [TestMethod]
    public async Task RepeatingHiddenPagesCannotLoopOrEraseTheLocalTree()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var pages = 0;
        _routes[Children] = _ =>
        {
            Assert.IsTrue(++pages <= 2, "隐藏页没有及时去重。");
            return Data(new { records = new[] { new { privacyStatus = "PRIVATE" } }, hasMore = true });
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
        Assert.AreEqual(2, pages);
    }

    [TestMethod]
    public async Task DownloadChecksTheTransferAndItsRecordBeforeContactingStorage()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        using var output = new MemoryStream();
        _routes["/object"] = _ => throw new AssertFailedException("受保护的下载清单不应访问存储。");
        _routes[Manifest] = _ => Data(new { downLoads = new[] { new { encryptInfo = new { enabled = true } } } });
        await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.DownloadAsync(FileItem, output, default));
        _routes[Manifest] = _ => Data(new { downLoads = new[] { new { record = new { id = FileItem.Id,
            storage = new { e2eeStatus = "open" } } } } });
        await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.DownloadAsync(FileItem, output, default));
        _routes[Manifest] = _ => Data(new { downLoads = new[] { new { record = new { id = FileItem.Id,
            privacyStatus = "private" } } } });
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.DownloadAsync(FileItem, output, default));
        _routes[Manifest] = _ => Data(new { downLoads = new[] { new { encryptInfo = "unknown" } } });
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(() =>
            drive.DownloadAsync(FileItem, output, default));
        Assert.IsTrue(error.IsUnconfirmed);
        Assert.AreEqual(0L, output.Length);
        Assert.AreEqual(1, _exchanges);
    }

    [TestMethod]
    public async Task DownloadRejectsMissingAmbiguousOrStaleManifestRecords()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        using var output = new MemoryStream();
        _routes["/object"] = _ => throw new AssertFailedException("下载清单不匹配时不应访问存储。");
        var valid = new { record = new { id = FileItem.Id } };
        object[][] cases =
        [
            [], [valid, valid], [new { }], [new { record = new { id = "9002" } }],
            [new { fileId = "9002", valid.record }],
            [new { record = new { id = FileItem.Id, revision = "32" } }],
            [new { record = new { id = FileItem.Id, size = 10 } }],
            [new { record = new { id = FileItem.Id, sha1 = new string('0', 40) } }],
            [new { record = new { id = FileItem.Id, status = "deleted" } }]
        ];
        foreach (var downLoads in cases)
        {
            _routes[Manifest] = _ => Data(new { downLoads });
            await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadAsync(FileItem, output, default));
        }
        Assert.AreEqual(0L, output.Length);
    }

    [TestMethod]
    public async Task IncompleteOrRepeatedPagesNeverProduceAPartialSnapshot()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var records = new[] { new { id = "7", parentId = "0", name = "目录", type = "folder" } };
        _routes[Children] = _ => Data(new { records, hasMore = true });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
        _routes[Children] = _ => Data(new { records, hasMore = false, allCount = 2 });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
        _routes[Children] = _ => Data(new { records, hasMore = false });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync("8", default));
        _routes[Children] = _ => Data(new { records = Array.Empty<object>(), hasMore = true });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
        _routes[Children] = _ => Data(new { records, hasMore = false, userId = "123" });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync("../bad", default));
    }

    [TestMethod]
    public async Task DownloadStreamsRawBytesAcrossValidatedRedirectsWithoutCookies()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        using var output = new MemoryStream();
        _routes["/object"] = _ => Redirect("https://cdn.mi.com/two");
        _routes["/two"] = _ => Redirect("/three");
        _routes["/three"] = _ => new() { Content = new StreamContent(new ChunkedStream(Content, output)) };
        await drive.DownloadAsync(FileItem, output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
        Assert.IsTrue(output.CanWrite);
    }

    [TestMethod]
    [DataRow("http://cdn.mi.com/secret")]
    [DataRow("https://download.mi.com.invalid/secret")]
    [DataRow("https://i.mi.com@cdn.mi.com/secret")]
    [DataRow("https://127.0.0.1/secret")]
    [DataRow("https://cdn.mi.com:8453/secret")]
    [DataRow("https://account.xiaomi.com/pass/serviceLogin")]
    public async Task RejectsUntrustedStorageLinksAndRedirects(string target)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        using var output = new MemoryStream();
        _routes[Detail] = _ => Metadata(target);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadAsync(FileItem, output, default));
        _routes.Remove(Detail);
        _routes["/object"] = _ => Redirect(target);
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadAsync(FileItem, output, default));
        Assert.AreEqual(0L, output.Length);
    }

    [TestMethod]
    public async Task DownloadChecksVersionEncryptionLengthAndDetailOnlyHash()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            drive.DownloadAsync(FileItem with { Revision = "32" }, output, default));
        _routes[Detail] = _ => Data(new { encryptInfo = new { enabled = true } });
        await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.DownloadAsync(FileItem, output, default));
        _routes.Remove(Detail);
        _routes["/object"] = _ => new() { Content = new ByteArrayContent([0]) };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadAsync(FileItem, output, default));
        Assert.AreEqual(0L, output.Length);
        _routes["/object"] = _ => new() { Content = new ByteArrayContent(new byte[Content.Length]) };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            drive.DownloadAsync(FileItem with { Sha1 = null }, output, default));
    }

    [TestMethod]
    public async Task SignOutDrainsActiveDownloadAndLeavesDestinationOpen()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        using var output = new MemoryStream();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _routes["/object"] = _ => new() { Content = new StreamContent(new WaitingStream(reading)) };
        var download = drive.DownloadAsync(FileItem, output, default);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await drive.SignOutAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<OperationCanceledException>(() => download);
        Assert.IsTrue(output.CanWrite);
        Assert.AreEqual(0L, output.Length);
        Assert.IsFalse(File.Exists(SessionPath));
    }

    [TestMethod]
    public async Task DownloadReportsTimeoutAndRedactsTransportErrors()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        using var output = new MemoryStream();
        _routes["/object"] = _ => throw new TaskCanceledException(Download);
        await Assert.ThrowsAsync<TimeoutException>(() => drive.DownloadAsync(FileItem, output, default));
        _routes["/object"] = _ => throw new HttpRequestException(Download);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => drive.DownloadAsync(FileItem, output, default));
        Assert.DoesNotContain("offline-signature", error.ToString());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => drive.DownloadAsync(FileItem, output, cancelled.Token));
    }

    private sealed class WaitingStream(TaskCompletionSource reading) : MemoryStream
    {
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            reading.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class ChunkedStream(byte[] input, MemoryStream output) : MemoryStream(input, writable: false)
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Assert.AreEqual(Position, output.Length, "每块都应先交付，再继续读取。");
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], cancellationToken);
        }
    }

    private sealed class OfflineHttp(XiaomiDriveTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(test.Respond(request));
        }
    }

    private static string Cookie(HttpRequestMessage request) =>
        request.Headers.TryGetValues("Cookie", out var values) ? values.Single() : "";

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        Interlocked.Increment(ref _requests);
        var uri = request.RequestUri!;
        var query = HttpUtility.ParseQueryString(uri.Query);
        var keybagPost = uri.AbsolutePath is KeybagPush or KeybagVerify or KeybagHistory;
        if (keybagPost) Assert.AreEqual(HttpMethod.Post, request.Method);
        if (request.Method == HttpMethod.Post)
        {
            if (!keybagPost) Assert.AreNotEqual("i.mi.com", uri.Host);
            Assert.AreNotEqual("account.xiaomi.com", uri.Host);
            Assert.AreEqual("application/x-www-form-urlencoded", request.Content?.Headers.ContentType?.MediaType);
        }
        else Assert.AreEqual(HttpMethod.Get, request.Method);
        Assert.AreEqual("https", uri.Scheme);
        Assert.IsNull(request.Headers.Authorization);
        var cookie = Cookie(request);
        switch (uri.AbsolutePath)
        {
            case Login:
                Assert.AreEqual("account.xiaomi.com", uri.Host);
                Assert.AreEqual("i.mi.com", query["sid"]);
                Assert.AreEqual(Callback, query["callback"]);
                Assert.AreEqual("true", query["_json"]);
                if (cookie.Length > 0)
                    Assert.AreEqual($"userId={Account}; passToken=offline-pass", cookie);
                break;
            case Poll:
            case Qr:
                Assert.IsTrue(cookie.StartsWith("deviceId=wb_", StringComparison.Ordinal));
                Assert.DoesNotContain("Token", cookie);
                break;
            case AccountProtection:
            case Manifest:
            case Children:
            case Detail:
            case OtherDetail:
            case string path when keybagPost || path.StartsWith("/note/", StringComparison.Ordinal) ||
                path.StartsWith("/sfs/", StringComparison.Ordinal) || path.StartsWith("/gallery/", StringComparison.Ordinal):
                Assert.AreEqual("i.mi.com", uri.Host);
                Assert.IsTrue(cookie.StartsWith($"userId={Account}; serviceToken=offline-service", StringComparison.Ordinal));
                Assert.DoesNotContain("passToken", cookie);
                break;
            default:
                Assert.AreEqual("", cookie);
                Assert.IsNull(request.Headers.Referrer);
                break;
        }
        if (_routes.TryGetValue(uri.AbsolutePath, out var respond))
            return respond(request);

        return uri.AbsolutePath switch
        {
            "/api/user/login" when uri.Host == "i.mi.com" => Data(new { loginUrl = Entry }),
            Login when cookie.Length == 0 => Json(new { code = 70016, sid = "i.mi.com",
                callback = Callback, _sign = "offline", serviceParam = "{}", qs = "a+b" }),
            Login => Grant(),
            Qr when query["sid"] == "i.mi.com" && query["qs"] == "a+b" && query["callback"] == Callback =>
                Json(new { code = 0, qr = ImageUrl, lp = PollUrl, timeout = 300,
                    loginUrl = "https://c3.account.xiaomi.com/longPolling/login?ticket=offline-ticket&sid=i.mi.com" }),
            "/pass/qr/login" => new() { Content = new ByteArrayContent(Png) },
            Poll when _displayed > 0 => Grant(),
            "/sts" when uri.Host == "i.mi.com" => Exchange(Account),
            Children => Empty(),
            Detail => Metadata(Download),
            Manifest when query["ids"] == "[\"9001\"]" && query["jsonpCallback"] == "download" =>
                Data(new { downLoads = new[] { new { record = new { id = FileItem.Id, size = Content.Length,
                    revision = FileItem.Revision, sha1 = FileItem.Sha1 }, encryptInfo = (object?)null,
                    jsonpUrl = "https://ignored.invalid/unused" } } }),
            _ => throw new AssertFailedException("发生意外的 HTTP 请求。")
        };
    }

    private static HttpResponseMessage Grant(bool persistent = true)
    {
        var result = Json(new { code = 0, securityStatus = 0, userId = long.Parse(Account),
            passToken = "offline-pass", location = Callback });
        result.Headers.Add("Set-Cookie", "passToken=offline-pass; Domain=.account.xiaomi.com; Path=/; Secure; HttpOnly" +
            (persistent ? "; Max-Age=600" : ""));
        return result;
    }

    private HttpResponseMessage Exchange(string user)
    {
        var result = Redirect("https://i.mi.com/");
        result.Headers.Add("Set-Cookie", $"userId={user}; Path=/; Secure");
        result.Headers.Add("Set-Cookie", $"serviceToken=offline-service{Interlocked.Increment(ref _exchanges)}; Path=/; Secure");
        return result;
    }

    private static HttpResponseMessage Redirect(string url) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } };

    private static HttpResponseMessage Metadata(string address) => Data(new
    {
        id = FileItem.Id, size = Content.Length, sha1 = FileItem.Sha1, revision = 31,
        storage = new { downloadUrl = address }
    });

    private static HttpResponseMessage Empty() => Data(new { records = Array.Empty<object>(), hasMore = false });

    private static HttpResponseMessage Data(object data) => Json(new { code = 0, data });

    private static HttpResponseMessage Json(object body) =>
        new() { Content = new StringContent("&&&START&&&" + JsonSerializer.Serialize(body)) };

    public void Dispose() => _directory.Delete(recursive: true);
}
