using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Tests;

public sealed partial class XiaomiDriveTests
{
    private const string RecordingListPath = "/sfs/ns/recorder/dir/0/list";
    private const string RecordingBlocksPath = "/sfs/ns/recorder/file/9001/block/storage";
    private const string RecordingUrlPath = "/sfs/ns/recorder/file/9001/storage/geturl";
    private const string RecordingUrl = "https://files.xmssdn.micloud.mi.com/audio?sig=offline-recording-signature";
    private static CloudServiceItem RecordingItem => new(FileItem.Id, "录音.mp3", Size: Content.Length, Sha1: FileItem.Sha1);

    [TestMethod]
    public async Task RecordingListsAcceptEmptySuccessEnvelopesAndStillCheckTheAccount()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        foreach (var envelope in new object[]
        {
            new { code = 0 }, new { result = "ok", data = (object?)null },
            new { code = 0, data = new { list = (object?)null } }
        })
        {
            _routes[RecordingListPath] = _ => Json(envelope);
            var page = await drive.ListRecordingsAsync(null, default);
            Assert.IsEmpty(page.Items);
            Assert.IsNull(page.NextPage);
        }

        foreach (var envelope in new object[]
        {
            new { result = "error" },
            new { code = 0, data = "invalid" }, new { code = 0, data = new { list = "invalid" } },
            new { code = 0, userId = "other" },
            new { code = 0, data = new { userId = "other", list = (object?)null } }
        })
        {
            _routes[RecordingListPath] = _ => Json(envelope);
            await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListRecordingsAsync(null, default));
        }

        _routes[RecordingListPath] = _ =>
        {
            var response = Json(new { result = "ok" });
            response.Headers.Add("Set-Cookie", "userId=other; Path=/; Secure");
            return response;
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListRecordingsAsync(null, default));
    }

    [TestMethod]
    public async Task RecordingBusinessErrorsIdentifyTheStageAndOnlyExposeShortDecimalCodes()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        Task DownloadAsync() => drive.DownloadRecordingAsync(RecordingItem, Stream.Null, default);
        static HttpResponseMessage Failure(object code) => Json(new
        {
            code, result = "error", description = "private description", reason = "private reason",
            data = new { url = RecordingUrl }
        });

        _routes[RecordingListPath] = _ => Json(new { code = 999, result = "ok" });
        var list = await Assert.ThrowsAsync<CloudRecordingException>(() => drive.ListRecordingsAsync(null, default));
        Assert.Contains("录音列表", list.Message);
        Assert.Contains("999", list.Message);

        _routes[RecordingBlocksPath] = _ => Failure(10001);
        var storage = await Assert.ThrowsAsync<CloudRecordingException>(DownloadAsync);
        Assert.Contains("存储信息", storage.Message);
        Assert.Contains("10001", storage.Message);
        Assert.DoesNotContain("private", storage.ToString());
        Assert.DoesNotContain("offline-recording-signature", storage.ToString());

        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Failure("123456");
        var link = await Assert.ThrowsAsync<CloudRecordingException>(DownloadAsync);
        Assert.Contains("下载地址", link.Message);
        Assert.Contains("123456", link.Message);
        Assert.DoesNotContain("private", link.ToString());
        Assert.DoesNotContain("offline-recording-signature", link.ToString());

        _routes[RecordingUrlPath] = _ => Json(new { result = "error" });
        var fallback = await Assert.ThrowsAsync<CloudRecordingException>(DownloadAsync);
        foreach (var code in new object[]
        {
            "00123", "1234567", " 123", "+123", -123, 1.5, "1e4", "１２３", "123\n", RecordingUrl,
            new { privateData = "hidden" }
        })
        {
            _routes[RecordingUrlPath] = _ => Failure(code);
            var invalid = await Assert.ThrowsAsync<CloudRecordingException>(DownloadAsync);
            Assert.AreEqual(fallback.Message, invalid.Message);
            Assert.IsNull(invalid.InnerException);
        }

        foreach (var result in new[] { 401, 403 })
        {
            _routes[RecordingUrlPath] = _ => Json(new { R = result, code = 10001 });
            await Assert.ThrowsAsync<CloudItemAccessException>(DownloadAsync);
        }
        foreach (var code in new[] { 3, 401, 403, 70016 })
        {
            _routes[RecordingUrlPath] = _ => Failure(code);
            await Assert.ThrowsAsync<CloudItemAccessException>(DownloadAsync);
        }
        Assert.AreEqual(1, _exchanges);
    }

    [TestMethod]
    public async Task RecordingStorageRequiresDataAndReportsOtherRegionsWithoutFollowingLinks()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        Task DownloadAsync() => drive.DownloadRecordingAsync(RecordingItem, Stream.Null, default);
        _routes[RecordingBlocksPath] = _ => Json(new { code = 0 });
        Assert.Contains("存储信息", (await Assert.ThrowsAsync<CloudRecordingException>(DownloadAsync)).Message);
        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Json(new { result = "ok", data = (object?)null });
        Assert.Contains("下载地址", (await Assert.ThrowsAsync<CloudRecordingException>(DownloadAsync)).Message);

        var requests = _requests;
        var region = new { code = 308, result = "ok", data = new { redirectUrl = "https://unknown.invalid/other" } };
        _routes[RecordingListPath] = _ => Json(region);
        _routes[RecordingUrlPath] = _ => Json(region);
        var listError = await Assert.ThrowsAsync<CloudRecordingException>(() => drive.ListRecordingsAsync(null, default));
        var downloadError = await Assert.ThrowsAsync<CloudRecordingException>(DownloadAsync);
        Assert.Contains("区域", listError.Message);
        Assert.DoesNotContain("unknown.invalid", listError.Message);
        Assert.AreEqual(listError.Message, downloadError.Message);
        Assert.AreEqual(requests + 3, _requests);
    }

    [TestMethod]
    public async Task RecordingsKeepFirstIdAndUseCreationTimeWithoutChangingRawOffset()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var first = new { id = 9001, name = "会议.mp3", size = Content.Length, sha1 = FileItem.Sha1,
            modify_time = "", create_time = 1700000000000L };
        var duplicate = new { id = "9001", name = "重复.mp3", size = Content.Length, sha1 = FileItem.Sha1 };
        object[] list = [first, .. Enumerable.Repeat(duplicate, 49)];
        _routes[RecordingListPath] = _ => Data(new { list });
        var page = await drive.ListRecordingsAsync("50", default);
        Assert.AreEqual("100", page.NextPage);
        Assert.AreEqual(0, page.ProtectedCount);
        var item = page.Items.Single();
        Assert.AreEqual("会议.mp3", item.Name);
        Assert.AreEqual(first.create_time, item.Modified?.ToUnixTimeMilliseconds());

        list[1] = new { id = "9001", name = "缺摘要.mp3", size = Content.Length };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListRecordingsAsync(null, default));
        list[1] = new { id = "9001", encryptInfo = "unknown" };
        await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.ListRecordingsAsync(null, default));
    }

    [TestMethod]
    public async Task RecordingRestrictionsAndDeletionsSuppressAllCopiesRegardlessOfOrder()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        static object Row(int id) => new { id, name = "会议.mp3", size = Content.Length, sha1 = FileItem.Sha1 };
        object[] list =
        [
            Row(1), new { id = "1", showStatus = "HIDDEN" }, new { id = 1, privacyStatus = "private" },
            new { id = "2", status = "deleted" }, Row(2), Row(3), new { id = 3, status = "purged" },
            new { id = 4, storage = new { isPrivate = true } }, Row(4), new { id = "4", encryptInfo = true },
            Row(6), new { id = 6, status = "private" }, new { id = 6, status = "deleted" },
            .. Enumerable.Repeat(Row(5), 37)
        ];
        foreach (var rows in new[] { list, list.Reverse().ToArray() })
        {
            _routes[RecordingListPath] = _ => Data(new { list = rows });
            var page = await drive.ListRecordingsAsync("50", default);
            Assert.AreEqual("5", page.Items.Single().Id);
            Assert.AreEqual(3, page.ProtectedCount);
            Assert.AreEqual("100", page.NextPage);
        }

        foreach (var row in new object[]
        {
            new { id = 1, e2eeStatus = "unknown" },
            new { id = 1, status = "deleted", e2eeStatus = "unknown" },
            new { id = 1, isPrivate = true, storage = new { e2eeStatus = "unknown" } },
            new { id = 1, encryptInfo = true, e2eeStatus = "unknown" },
            new { id = 1, e2eeStatus = "open", storage = new { encryptInfo = "unknown" } },
            new { id = 1, storage = new { encryptInfo = true, e2eeStatus = "unknown" } }
        })
        {
            _routes[RecordingListPath] = _ => Data(new { list = new object[] { new { id = 1, isPrivate = true }, row } });
            var error = await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.ListRecordingsAsync(null, default));
            Assert.IsTrue(error.IsUnconfirmed);
        }
    }

    [TestMethod]
    public async Task RecordingsAdvanceByRawPageLengthAndParseBothNameFormats()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var pages = 0;
        _routes[RecordingListPath] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.AreEqual("50", query["limit"]);
            Assert.IsTrue(long.TryParse(query["ts"], out _));
            Assert.IsTrue(long.TryParse(query["_dc"], out _));
            if (++pages == 1)
            {
                Assert.AreEqual("0", query["offset"]);
                object[] list =
                [
                    new { id = "10000000000000004", type = "file", parent_id = "0",
                        name = "会议_下午.m4a_3661_3_1700000000000_1700000000123", modify_time = 1700000000123L,
                        size = Content.Length, sha1 = FileItem.Sha1 },
                    new { status = "deleted" }, new { privacyStatus = "private" },
                    new { storage = new { e2eeStatus = "open" } },
                    .. Enumerable.Range(1, 46).Select(id => new { id, encryptInfo = true })
                ];
                return Data(new { list });
            }

            Assert.AreEqual("50", query["offset"]);
            return Data(new { list = new[]
            {
                new { id = 9001, name = "通话_上午.MP3_1_1700000000000_1700000000123",
                    size = "65000", sha1 = FileItem.Sha1, create_time = "1700000000123" }
            } });
        };

        var first = await drive.ListRecordingsAsync(null, default);
        Assert.AreEqual(1, pages);
        Assert.AreEqual("50", first.NextPage);
        Assert.AreEqual(48, first.ProtectedCount);
        var item = first.Items.Single();
        Assert.AreEqual("10000000000000004", item.Id);
        Assert.AreEqual("会议_下午.m4a", item.Name);
        Assert.AreEqual("应用录音 · 1:01:01", item.Description);
        Assert.AreEqual(1700000000123L, item.Modified?.ToUnixTimeMilliseconds());
        Assert.AreEqual(Content.LongLength, item.Size);
        Assert.AreEqual(FileItem.Sha1, item.Sha1);
        var last = await drive.ListRecordingsAsync(first.NextPage, default);
        Assert.IsNull(last.NextPage);
        Assert.AreEqual(2, pages);
        Assert.AreEqual("通话_上午.MP3", last.Items.Single().Name);
        Assert.AreEqual("通话录音 · 约 01:05", last.Items.Single().Description);
    }

    [TestMethod]
    public async Task RecordingsRejectInvalidOffsetsMissingDigestsAndUnknownProtection()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var requests = _requests;
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListRecordingsAsync("1&offset=0", default));
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListRecordingsAsync("9223372036854775807", default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            drive.DownloadRecordingAsync(RecordingItem with { Sha1 = null }, Stream.Null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            drive.DownloadRecordingAsync(RecordingItem with { Id = "../1" }, Stream.Null, default));
        Assert.AreEqual(requests, _requests);
        _routes[RecordingListPath] = _ => Data(new { list = new[] { new { id = 1, name = "录音.amr", size = 20 } } });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListRecordingsAsync(null, default));
        _routes[RecordingListPath] = _ => Data(new { list = new[] { new { encryptInfo = "unknown" } } });
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.ListRecordingsAsync(null, default));
        Assert.IsTrue(error.IsUnconfirmed);
    }

    [TestMethod]
    public async Task RecordingPreviewAndSaveUseTheSameVerifiedAudioWithoutRequiringBlockCredentials()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var item = RecordingItem;
        var blockChecks = 0;
        _routes[RecordingBlocksPath] = request =>
        {
            Assert.AreEqual("https://i.mi.com/record", request.Headers.Referrer?.AbsoluteUri);
            Assert.AreEqual("https://i.mi.com", request.Headers.GetValues("Origin").Single());
            blockChecks++;
            return Json(new { result = "ok", data = new { encryptInfo = (object?)null } });
        };
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl["https:".Length..] });
        _routes["/audio"] = request =>
        {
            Assert.AreEqual(RecordingUrl, request.RequestUri!.AbsoluteUri);
            Assert.IsFalse(request.Headers.Contains("Origin"));
            Assert.AreEqual("", Cookie(request));
            return new() { Content = new ByteArrayContent(Content) };
        };
        Task DownloadAsync(Stream output, CancellationToken token) => drive.DownloadRecordingAsync(item, output, token);
        await using var preview = await CloudMediaFiles.OpenPreviewAsync(item, DownloadAsync, default);
        var audio = new byte[Content.Length];
        await preview.ReadExactlyAsync(audio);
        CollectionAssert.AreEqual(Content, audio);
        var file = await CloudMediaFiles.SaveAsync(_directory.FullName, item, DownloadAsync, default);
        CollectionAssert.AreEqual(Content, await File.ReadAllBytesAsync(file));
        Assert.AreEqual(2, blockChecks);
    }

    [TestMethod]
    public async Task RecordingRechecksProtectionBeforeReplacingAnExpiredLink()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        int checks = 0, links = 0;
        _routes[RecordingBlocksPath] = _ => ++checks == 1
            ? Data(new { kss = new { blocks = new[] { new { size = Content.Length, sha1 = FileItem.Sha1 } } } })
            : Data(new { encryptInfo = new { enabled = true } });
        _routes[RecordingUrlPath] = _ =>
        {
            links++;
            return Data(new { url = RecordingUrl });
        };
        _routes["/audio"] = _ => new(HttpStatusCode.Forbidden);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<CloudEncryptionException>(() =>
            drive.DownloadRecordingAsync(RecordingItem, output, default));
        Assert.AreEqual(2, checks);
        Assert.AreEqual(1, links);
        Assert.AreEqual(0L, output.Length);
        Assert.AreEqual(1, _exchanges);
    }

    [TestMethod]
    public async Task RecordingRetriesAnExpiredStorageUrlBeforeWritingAnyBytes()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        int links = 0;
        _routes[RecordingBlocksPath] = _ => Data(new { kss = (object?)null, e2eeStatus = "close" });
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl + ++links });
        _routes["/audio"] = request => request.RequestUri!.AbsoluteUri == RecordingUrl + "1"
            ? new(HttpStatusCode.Gone) : new() { Content = new ByteArrayContent(Content) };
        using var output = new MemoryStream();
        await drive.DownloadRecordingAsync(RecordingItem, output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
        Assert.AreEqual(2, links);
        Assert.AreEqual(1, _exchanges);
    }

    [TestMethod]
    public async Task RecordingDistinguishesMissingProtectionInfoAndServiceFailuresBeforeDownload()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        Task DownloadAsync() => drive.DownloadRecordingAsync(RecordingItem, Stream.Null, default);
        _routes[RecordingBlocksPath] = _ => Data(new { });
        Assert.IsTrue((await Assert.ThrowsAsync<CloudEncryptionException>(DownloadAsync)).IsUnconfirmed);
        _routes[RecordingBlocksPath] = _ => Data(new { kss = "unknown", encryptInfo = false });
        Assert.IsTrue((await Assert.ThrowsAsync<CloudEncryptionException>(DownloadAsync)).IsUnconfirmed);
        _routes[RecordingBlocksPath] = _ => Json(new { code = 50202, reason = "private metadata" });
        var missing = await Assert.ThrowsAsync<CloudRecordingException>(DownloadAsync);
        Assert.Contains("不存在", missing.Message);
        Assert.DoesNotContain("private metadata", missing.ToString());
        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Json(new { result = "ok", code = 999, data = new { url = RecordingUrl } });
        var noLink = await Assert.ThrowsAsync<CloudRecordingException>(DownloadAsync);
        Assert.Contains("下载地址", noLink.Message);
        Assert.DoesNotContain("offline-recording-signature", noLink.ToString());
    }

    [TestMethod]
    public async Task RecordingChecksProtectionThenStreamsTheOriginalByCookieFreeGetAndVerifiesSha1()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var checkedBlocks = false;
        _routes[RecordingBlocksPath] = _ =>
        {
            checkedBlocks = true;
            return Data(new { kss = new { }, encryptInfo = false });
        };
        _routes[RecordingUrlPath] = _ =>
        {
            Assert.IsTrue(checkedBlocks);
            return Data(new { url = RecordingUrl });
        };
        using var output = new MemoryStream();
        _routes["/audio"] = request =>
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual("", Cookie(request));
            Assert.AreEqual(RecordingUrl, request.RequestUri!.AbsoluteUri);
            return new() { Content = new StreamContent(new ChunkedStream(Content, output)) };
        };
        await drive.DownloadRecordingAsync(RecordingItem, output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
        Assert.IsTrue(output.CanWrite);

        _routes["/audio"] = _ => new() { Content = new ByteArrayContent(new byte[Content.Length]) };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            drive.DownloadRecordingAsync(RecordingItem, Stream.Null, default));
    }

    [TestMethod]
    public async Task RecordingStorageRejectsErrorDocumentsBeforeWritingOrExposingDetails()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl });
        using var output = new MemoryStream();
        foreach (var mediaType in new[]
        {
            "application/json", "application/problem+json", "Text/Html", "application/xhtml+xml", "text/xml"
        })
        {
            _routes["/audio"] = _ => new() { Content = new StringContent("private error", Encoding.UTF8, mediaType) };
            var error = await Assert.ThrowsAsync<CloudRecordingException>(() =>
                drive.DownloadRecordingAsync(RecordingItem, output, default));
            Assert.Contains("录音存储", error.Message);
            Assert.DoesNotContain("private", error.ToString());
            Assert.DoesNotContain("offline-recording-signature", error.ToString());
            Assert.AreEqual(0L, output.Length);
        }

        foreach (var body in new[]
        {
            "\uFEFF \r\n{ \"code\": 12345, \"message\": \"private\" }", "&&&START&&&{\"error\":\"private\"}",
            "  <!DOCTYPE HTML><html>private</html>", "<HTML lang='zh'>private</HTML>",
            "[{\"error\":\"private\"}]", "<?xml version=\"1.0\"?><Error>private</Error>"
        })
        {
            _routes["/audio"] = _ => new()
            {
                Content = new StreamContent(new FragmentedRecordingStream(Encoding.UTF8.GetBytes(body)))
                {
                    Headers = { ContentType = new("application/octet-stream") }
                }
            };
            var error = await Assert.ThrowsAsync<CloudRecordingException>(() =>
                drive.DownloadRecordingAsync(RecordingItem, output, default));
            Assert.Contains("录音存储", error.Message);
            Assert.DoesNotContain("private", error.ToString());
            Assert.DoesNotContain("12345", error.Message);
            Assert.AreEqual(0L, output.Length);
        }

        _routes["/audio"] = _ => new() { Content = new ByteArrayContent("{\"error\":\"private\"}"u8.ToArray()) };
        var untyped = await Assert.ThrowsAsync<CloudRecordingException>(() =>
            drive.DownloadRecordingAsync(RecordingItem, output, default));
        Assert.Contains("录音存储", untyped.Message);
        Assert.AreEqual(0L, output.Length);

        _routes["/audio"] = _ => new()
        {
            Content = new ByteArrayContent(Content) { Headers = { ContentType = new("audio/mpeg") } }
        };
        await drive.DownloadRecordingAsync(RecordingItem, output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
    }

    [TestMethod]
    public async Task RecordingStreamsBinaryPrefixesIntactAcrossTheInspectionBoundary()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl });
        foreach (var prefix in new[] { "{", "[", "<html5>", "  ", "&&&", "ID3" })
        {
            byte[] bytes = [.. Encoding.UTF8.GetBytes(prefix), .. Content, .. new byte[128], .. Content];
            var item = RecordingItem with { Size = bytes.Length, Sha1 = Convert.ToHexString(SHA1.HashData(bytes)) };
            _routes["/audio"] = _ => new() { Content = new StreamContent(new FragmentedRecordingStream(bytes)) };
            using var output = new MemoryStream();
            await drive.DownloadRecordingAsync(item, output, default);
            CollectionAssert.AreEqual(bytes, output.ToArray());
        }
    }

    private sealed class FragmentedRecordingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..1], token);
    }

    [TestMethod]
    public async Task OnlyRecordingsAcceptAFullByteRangeOnOkAndVerifyThePayload()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        static HttpResponseMessage FullRange(byte[] bytes) => new()
        {
            Content = new ByteArrayContent(bytes)
            {
                Headers = { ContentLength = Content.Length, ContentRange = new(0, Content.Length - 1, Content.Length) }
            }
        };

        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl });
        _routes["/audio"] = _ => FullRange(Content);
        using var output = new MemoryStream();
        await drive.DownloadRecordingAsync(RecordingItem, output, default);
        CollectionAssert.AreEqual(Content, output.ToArray());
        foreach (var bytes in new byte[][] { Content[..^1], [.. Content, 0], new byte[Content.Length] })
        {
            _routes["/audio"] = _ => FullRange(bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                drive.DownloadRecordingAsync(RecordingItem, Stream.Null, default));
        }

        var storageRequests = 0;
        _routes["/object"] = _ =>
        {
            storageRequests++;
            return FullRange(Content);
        };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            drive.DownloadAsync(FileItem with { Sha1 = null }, Stream.Null, default));
        var photo = await LoadGalleryItemAsync(drive);
        _routes[GalleryStorage] = _ => Data(new { url = GalleryLink });
        var payload = JsonSerializer.Serialize(new { meta = "offline", url = Download });
        _routes["/kss_web/rd"] = _ => new() { Content = new StringContent($"download({payload})") };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.DownloadGalleryAsync(photo, Stream.Null, default));
        Assert.AreEqual(2, storageRequests);
    }

    [TestMethod]
    public async Task RecordingRejectsPartialAmbiguousOrEncodedRangesBeforeWriting()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl });
        using var output = new MemoryStream();
        Task DownloadAsync() => drive.DownloadRecordingAsync(RecordingItem, output, default);
        var size = Content.Length;
        async Task RejectAsync(Action<HttpContentHeaders> change)
        {
            _routes["/audio"] = _ =>
            {
                var content = new ByteArrayContent(Content);
                content.Headers.ContentRange = new(0, size - 1, size);
                change(content.Headers);
                return new() { Content = content };
            };
            await Assert.ThrowsAsync<InvalidDataException>(DownloadAsync);
            Assert.AreEqual(0L, output.Length);
        }

        await RejectAsync(headers => headers.ContentRange = new(1, size - 1, size));
        await RejectAsync(headers => headers.ContentRange = new(0, size - 2, size));
        await RejectAsync(headers => headers.ContentRange = new(0, size - 1, size + 1));
        await RejectAsync(headers => headers.ContentRange = new(0, size - 1));
        await RejectAsync(headers => headers.ContentRange = new(size));
        await RejectAsync(headers => headers.ContentRange!.Unit = "items");
        await RejectAsync(headers => headers.ContentLength = size + 1);
        await RejectAsync(headers => headers.ContentEncoding.Add("gzip"));
        await RejectAsync(headers => headers.TryAddWithoutValidation("Content-Range", "bytes 0-1/2"));
        await RejectAsync(headers =>
        {
            headers.Remove("Content-Range");
            headers.TryAddWithoutValidation("Content-Range", "invalid");
        });
        _routes["/audio"] = _ => new(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(Content) { Headers = { ContentRange = new(0, size - 1, size) } }
        };
        var error = await Assert.ThrowsAsync<HttpRequestException>(DownloadAsync);
        Assert.AreEqual(HttpStatusCode.PartialContent, error.StatusCode);
        Assert.AreEqual(0L, output.Length);
    }

    [TestMethod]
    public async Task RecordingRefusesRestrictedOrStaleMetadataBeforeContactingAudioStorage()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        using var output = new MemoryStream();
        Task DownloadAudioAsync() => drive.DownloadRecordingAsync(RecordingItem, output, default);

        _routes[RecordingBlocksPath] = _ => Data(new { encryptInfo = new { enabled = true } });
        await Assert.ThrowsAsync<CloudEncryptionException>(DownloadAudioAsync);
        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { e2eeStatus = "open" } });
        await Assert.ThrowsAsync<CloudEncryptionException>(DownloadAudioAsync);
        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl, showStatus = "HIDDEN" });
        await Assert.ThrowsAsync<CloudItemAccessException>(DownloadAudioAsync);
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl, storage = new { encryptInfo = true } });
        await Assert.ThrowsAsync<CloudEncryptionException>(DownloadAudioAsync);
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl, sha1 = new string('0', 40) });
        await Assert.ThrowsAsync<InvalidDataException>(DownloadAudioAsync);
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl, size = Content.Length + 1 });
        await Assert.ThrowsAsync<InvalidDataException>(DownloadAudioAsync);
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl, fileId = "9002" });
        await Assert.ThrowsAsync<InvalidDataException>(DownloadAudioAsync);
        _routes[RecordingUrlPath] = _ => Data(new { url = "https://cdn.mi.com.invalid/audio?sig=offline-secret" });
        var error = await Assert.ThrowsAsync<InvalidDataException>(DownloadAudioAsync);
        Assert.DoesNotContain("offline-secret", error.ToString());
        Assert.AreEqual(0L, output.Length);
    }

    [TestMethod]
    public async Task RecordingAccessDenialAndExpiredStorageUrlKeepDriveAuthorization()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Json(new { code = 403 });
        await Assert.ThrowsAsync<CloudItemAccessException>(() =>
            drive.DownloadRecordingAsync(RecordingItem, Stream.Null, default));
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl });
        _routes["/audio"] = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            drive.DownloadRecordingAsync(RecordingItem, Stream.Null, default));
        Assert.DoesNotContain("offline-recording-signature", error.ToString());
        Assert.AreEqual(1, _exchanges);
        Assert.IsEmpty((await drive.ListAsync(null, default)).Items);
    }

    [TestMethod]
    public async Task SignOutDrainsRecordingDownloadWithoutClosingDestination()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _routes[RecordingBlocksPath] = _ => Data(new { kss = new { } });
        _routes[RecordingUrlPath] = _ => Data(new { url = RecordingUrl });
        _routes["/audio"] = _ => new() { Content = new StreamContent(new WaitingStream(reading)) };
        using var output = new MemoryStream();
        var download = drive.DownloadRecordingAsync(RecordingItem, output, default);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await drive.SignOutAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<OperationCanceledException>(() => download);
        Assert.IsTrue(output.CanWrite);
        Assert.AreEqual(0L, output.Length);
    }
}
