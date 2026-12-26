using System.Net;
using System.Web;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Tests;

public sealed partial class XiaomiDriveTests
{
    private const string NoteListPath = "/note/full/page/";
    private const string NoteDetailPath = "/note/note/9001/";
    private static readonly CloudServiceItem NoteItem = new("9001", "笔记");

    [TestMethod]
    public async Task NotesFetchOnePageAndEscapeTheOpaqueSyncTag()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        const string cursor = "a+b/c==&limit=1";
        var pages = 0;
        _routes[NoteListPath] = request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.AreEqual("50", query["limit"]);
            Assert.IsTrue(long.TryParse(query["ts"], out _));
            if (++pages == 1)
            {
                Assert.IsNull(query["syncTag"]);
                object[] entries =
                [
                    new { id = 9007199254740993L, subject = "旧标题", extraInfo = """{"title":"例会"}""",
                        snippet = "<text>安排 &amp; 进度</text>", modifyDate = 1700000000001L },
                    new { id = "2", extraInfo = new { title = "   " }, subject = "提醒", createDate = "1234" },
                    new { id = "3", content = "<text>首行</text>\n<text>下一行</text>" },
                    new { status = "deleted" }, new { type = "folder" },
                    new { privacyStatus = "PRIVATE" }, new { storage = new { encryptInfo = true } },
                    new { extraInfo = """{"note_content_type":"secret","title":"隐藏"}""" },
                    new { setting = new { isPrivate = true } }
                ];
                return Data(new { entries, lastPage = false, syncTag = cursor });
            }
            Assert.AreEqual(cursor, query["syncTag"]);
            return Data(new { folders = new[] { new { id = 6 } }, lastPage = true, syncTag = cursor });
        };

        var first = await drive.ListNotesAsync(null, default);
        Assert.AreEqual(1, pages);
        Assert.AreEqual(4, first.ProtectedCount);
        Assert.HasCount(3, first.Items);
        Assert.AreEqual("9007199254740993", first.Items[0].Id);
        Assert.AreEqual("例会", first.Items[0].Name);
        Assert.AreEqual("安排 & 进度", first.Items[0].Description);
        Assert.AreEqual(1700000000001L, first.Items[0].Modified?.ToUnixTimeMilliseconds());
        Assert.AreEqual("提醒", first.Items[1].Name);
        Assert.AreEqual(1234L, first.Items[1].Modified?.ToUnixTimeMilliseconds());
        Assert.AreEqual("首行", first.Items[2].Name);
        Assert.AreEqual("下一行", first.Items[2].Description);
        Assert.AreEqual(cursor, first.NextPage);
        var last = await drive.ListNotesAsync(first.NextPage, default);
        Assert.IsEmpty(last.Items);
        Assert.IsNull(last.NextPage);
        Assert.AreEqual(2, pages);
    }

    [TestMethod]
    public async Task NoteListAcceptsResultOnlyAndStillChecksVisibilityAndPagination()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        object[] entries = [new { id = 9001, subject = "笔记" }, new { id = 9002, folderId = 2 }];
        var data = new { entries, lastPage = false, syncTag = "next" };
        _routes[NoteListPath] = _ => Json(new { result = "ok", data });
        var first = await drive.ListNotesAsync(null, default);
        Assert.AreEqual("9001", first.Items.Single().Id);
        Assert.AreEqual(1, first.ProtectedCount);
        Assert.AreEqual("next", first.NextPage);

        // micloud-cli 的笔记分页样本，末页仍带 syncTag。
        _routes[NoteListPath] = _ => new()
        {
            Content = new StringContent(
                """{"result":"ok","data":{"entries":[],"folders":[],"lastPage":true,"syncTag":"s"}}""")
        };
        var last = await drive.ListNotesAsync(first.NextPage, default);
        Assert.IsEmpty(last.Items);
        Assert.IsNull(last.NextPage);
    }

    [TestMethod]
    public async Task NoteListResultCannotOverrideStatusAccountOrPageValidation()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var data = new { lastPage = true };
        foreach (var envelope in new object[]
        {
            new { result = "ok", code = 10001, data },
            new { result = "ok", code = (object?)null, data },
            new { result = "ok", code = "", data },
            new { result = "ok", code = false, data },
            new { result = "ok", R = 500, data },
            new { result = "ok", R = (object?)null, data },
            new { result = "error", data },
            new { result = "ok", userId = "other", data },
            new { result = "ok", data = new { userId = "other", lastPage = true } },
            new { result = "ok" },
            new { result = "ok", data = (object?)null },
            new { result = "ok", data = new { entries = "invalid" } },
            new { result = "ok", data = new { lastPage = false } }
        })
        {
            _routes[NoteListPath] = _ => Json(envelope);
            await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListNotesAsync(null, default));
        }

        _routes[NoteListPath] = _ =>
        {
            var response = Json(new { result = "ok", data });
            response.Headers.Add("Set-Cookie", "userId=other; Path=/; Secure");
            return response;
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListNotesAsync(null, default));

        _routes[NoteListPath] = _ => Json(new { result = "ok", R = 403, data });
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.ListNotesAsync(null, default));
        _routes[NoteListPath] = _ => Json(new { result = "ok", code = 401, data });
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.ListNotesAsync(null, default));
        Assert.AreEqual(1, _exchanges);
    }

    [TestMethod]
    public async Task NoteDetailAndDriveListingStillRequireSuccessCode()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var entry = new { id = 9001, content = "正文" };
        _routes[NoteDetailPath] = _ => Json(new { result = "ok", data = new { entry } });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ReadNoteAsync(NoteItem, default));
        var data = new { records = Array.Empty<object>(), hasMore = false };
        _routes[Children] = _ => Json(new { result = "ok", data });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListAsync(null, default));
    }

    [TestMethod]
    public async Task NotePagesRejectStalledCursorsAndAmbiguousProtection()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[NoteListPath] = _ => Data(new { lastPage = false, syncTag = "same" });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListNotesAsync("same", default));
        _routes[NoteListPath] = _ => Data(new { lastPage = false });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ListNotesAsync(null, default));
        _routes[NoteListPath] = _ => Data(new { entries = new[] { new { e2eeStatus = "unknown" } } });
        var error = await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.ListNotesAsync(null, default));
        Assert.IsTrue(error.IsUnconfirmed);
    }

    [TestMethod]
    public async Task NoteDetailKeepsAllTextAndLineBreaksWithoutFormattingOrAttachmentIds()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var tail = new string('尾', 2048) + "  \n";
        var content = "<new-format/><text indent=\"1\"><size>议程</size></text><text><b>甲</b> &amp; 乙</text>\r\n" +
            "\r\n<quote><text>  1 < 2，List<T></text>\n<text>&lt;b&gt;</text></quote>\n" +
            "<input type=\"checkbox\" checked=\"true\" />核对<0/><br/><img imgdes=\"a > b\" fileid=\"offline-id\" />" + tail;
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, snippet = "截断摘要", content } });
        var text = await drive.ReadNoteAsync(NoteItem, default);
        Assert.AreEqual("议程\n甲 & 乙\r\n\r\n>   1 < 2，List<T>\n> <b>\n- [x] 核对\n[图片]" + tail, text);
    }

    [TestMethod]
    public async Task NoteOrdersContinuePerIndentAndRestartAfterParagraphs()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var content = """
            <new-format/><order indent="1" inputNumber="3" />出发
            <order indent="2" inputNumber="0" />车票
            <order indent="2" />住宿
            <order indent="3" />房间
            <order indent="1" inputNumber="0" />返程
            <order indent="2" />行李
            <text indent="2">备注</text><order indent="1" />核对
            <text indent="1"></text>
            <order indent="1" />签字
            """.ReplaceLineEndings("\n");
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, content } });

        Assert.AreEqual("3. 出发\n  1. 车票\n  2. 住宿\n    1. 房间\n4. 返程\n  1. 行李\n  备注\n1. 核对\n\n1. 签字",
            await drive.ReadNoteAsync(NoteItem, default));
    }

    [TestMethod]
    public async Task NoteTasksBulletsQuotesAndDividersRespectParagraphBoundaries()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        const string content = "<input type=\"checkbox\" indent=\"1\" level=\"3\" />买菜<0/>\n" +
            "<input checked='true' indent='2' type='checkbox' /><b>白菜</b>\n" +
            "<input type=\"checkbox\" checked=\"false\" />做饭<br/>" +
            "<bullet indent=\"1\">小火</bullet><bullet indent=\"2\" />慢炖<hr />" +
            "<quote><text>甲</text><text><i>乙</i></text>\r\n<text>丙</text></quote>" +
            "<quote>旧引用</quote>\n<align align=\"center\">完成</align>";
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, content } });

        Assert.AreEqual("- [ ] 买菜\n  - [x] 白菜\n- [ ] 做饭\n- 小火\n  - 慢炖\n---\n> 甲\n> 乙\r\n> 丙\n> 旧引用\n完成",
            await drive.ReadNoteAsync(NoteItem, default));
    }

    [TestMethod]
    public async Task NotePreviewsAndDetailsShowOnlyMediaLabelsWithoutFetchingAttachments()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        const string content = "<text>行程</text><img fileid=\"offline-id\" imgshow=\"0\" imgdes=\"甲 > 乙\" />\n" +
            "<sound id='offline-sound' />\n<video data=\"https://example.invalid/only-text\" />\n" +
            "☺ 1234.legacy<metadata></>\n☺ 普通笑脸";
        var photos = new[] { new { fileId = "1234.legacy", mimeType = "image/jpeg" } };
        var entry = new { id = 9001, content, setting = new { data = photos } };
        object[] files =
        [
            new { rawId = "old-sound", mimeType = "audio/mp4" },
            new { rawId = "", digest = "old-video", mimeType = "video/mp4" }
        ];
        _routes[NoteListPath] = _ => Data(new { entries = new object[]
        {
            entry,
            new { id = 2, subject = "旧附件", snippet = "☺ old-sound\n☺old-video\n☺ missing<metadata></>", files },
            new { id = 3, subject = "摘要", snippet = "<img fileid=\"incomplete-id" }
        } });
        _routes[NoteDetailPath] = _ => Data(new { entry });

        var before = _requests;
        var items = (await drive.ListNotesAsync(null, default)).Items;
        Assert.AreEqual("行程", items[0].Name);
        Assert.AreEqual("[图片] [音频] [视频] [图片] ☺ 普通笑脸", items[0].Description);
        Assert.AreEqual("[音频] [视频] [附件]", items[1].Description);
        Assert.AreEqual("[图片]", items[2].Description);
        Assert.AreEqual("行程\n[图片]\n[音频]\n[视频]\n[图片]\n☺ 普通笑脸", await drive.ReadNoteAsync(items[0], default));
        Assert.AreEqual(before + 2, _requests);
    }

    [TestMethod]
    public async Task NoteTextPreservesLiteralAnglesAndDecodesEntitiesOnlyOnce()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        const string literal = "  条件 x<0 && y>0，a<b && c>d，List<T>，List<I>，<自定义>，☺ 今天好 🌤️\r\n";
        const string content = literal + "&lt;img /&gt; &amp;lt; &#x4E2D;文";
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, content } });

        Assert.AreEqual(literal + "<img /> &lt; 中文", await drive.ReadNoteAsync(NoteItem, default));
    }

    [TestMethod]
    public async Task NoteIndentAndAutomaticNumbersStayBoundedForLargeAttributes()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        const string content = "<order indent=\"2147483647\" inputNumber=\"2147483647\" />甲\n" +
            "<order indent=\"2147483647\" inputNumber=\"0\" />乙";
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, content } });

        var text = await drive.ReadNoteAsync(NoteItem, default);
        Assert.IsLessThan(80, text.Length);
        CollectionAssert.AreEqual(new[] { "2147483647. 甲", "2147483648. 乙" }, text.Split('\n', StringSplitOptions.TrimEntries));
    }

    [TestMethod]
    public async Task NoteDetailRechecksIdentityPrivacyAndProtectionBeforeReturningText()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        const string content = "offline-private-note";
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = "9002", content } });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ReadNoteAsync(NoteItem, default));
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, userId = "99", content } });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ReadNoteAsync(NoteItem, default));
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, status = "deleted", content } });
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ReadNoteAsync(NoteItem, default));
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, status = "hidden", content } });
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.ReadNoteAsync(NoteItem, default));
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, extraInfo = new { isPrivate = 1 }, content } });
        var error = await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.ReadNoteAsync(NoteItem, default));
        Assert.DoesNotContain(content, error.ToString());
        _routes[NoteDetailPath] = _ => Data(new { entry = new { id = 9001, encryptInfo = new { }, content } });
        await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.ReadNoteAsync(NoteItem, default));
        _routes[NoteDetailPath] = _ => Data(new { e2eeStatus = "open", entry = new { id = 9001, content } });
        await Assert.ThrowsAsync<CloudEncryptionException>(() => drive.ReadNoteAsync(NoteItem, default));
        var requests = _requests;
        await Assert.ThrowsAsync<InvalidDataException>(() => drive.ReadNoteAsync(NoteItem with { Id = "../1" }, default));
        Assert.AreEqual(requests, _requests);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    public async Task DeniedNoteRechecksDriveRootAndKeepsValidAuthorization(int status)
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        var checks = 0;
        _routes[Children] = _ =>
        {
            checks++;
            return Empty();
        };
        _routes[NoteDetailPath] = _ => new HttpResponseMessage((HttpStatusCode)status);
        await Assert.ThrowsAsync<CloudItemAccessException>(() => drive.ReadNoteAsync(NoteItem, default));
        Assert.AreEqual(1, checks);
        Assert.AreEqual(1, _exchanges);
        Assert.IsTrue(File.Exists(SessionPath));
        Assert.IsEmpty((await drive.ListAsync(null, default)).Items);
    }

    [TestMethod]
    public async Task NotesRetryAfterConfirmedDriveSessionExpiry()
    {
        await using var drive = CreateDrive();
        await drive.SignInAsync(DisplayAsync, default);
        _routes[Children] = request => Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? Json(new { code = 401 }) : Empty();
        _routes[NoteDetailPath] = request => Cookie(request).Contains("offline-service1", StringComparison.Ordinal)
            ? Json(new { code = 401 }) : Data(new { entry = new { id = 9001, content = "正文" } });
        Assert.AreEqual("正文", await drive.ReadNoteAsync(NoteItem, default));
        Assert.AreEqual(2, _exchanges);
    }
}
