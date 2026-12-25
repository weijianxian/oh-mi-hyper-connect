using System.Text.Json;
using System.Threading.Channels;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiNotificationsTests
{
    private const string Phone = "v1:0:phone";
    private const string Peer = "1122334400000000000000000000000000000000000000000000000000000000";
    private const string Local = "A1B2C3D400000000000000000000000000000000000000000000000000000000";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow("noti_post", "trans")]
    [DataRow("noti_post", "handle")]
    [DataRow("noti_trans", "handle")]
    public async Task MiLinkPostsRequireTheCurrentAppAndDeviceAndDoNotInvokeActions(string type, string method)
    {
        await using var link = new Link();
        void Post(string content, string packageName = "test.chat", string target = Local) => link.Send(new
        {
            className = type, methodName = method,
            data = new
            {
                message = new
                {
                    packageName, notificationId = 1, content, timestamp = "1234",
                    senderDeviceId = Peer, targetDeviceId = target, action = "ignored"
                }
            }
        });
        await link.NegotiateAsync();
        Post("未确认");
        link.Results(("test.chat", 1), ("test.mail", -20001));
        await link.ExpectAsync("query");
        link.Query("test.chat");
        Post("错目标", target: Peer);
        Post("已拒绝", "test.mail");
        var invalid = new[] { ("noti_trans", "trans"), ("noti_post", "click"), ("other", "handle") };
        foreach (var (className, methodName) in invalid)
        {
            var message = new { packageName = "test.chat", notificationId = 1, content = "无效" };
            link.Send(new { className, methodName, data = new { message } });
        }
        Post("正文");
        link.Post("test.chat", "正文");
        link.Post("test.chat", "更新");
        await link.ExpectShownAsync("正文", "更新");
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task SelectionUsesBatchedDeltasAndRetainsConfirmedAppsAcrossPartialFailures()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Results(("test.chat", 1), ("test.mail", 1));
        await link.ExpectAsync("query");
        link.Query("test.chat", "test.mail");
        link.Post("test.chat", "原消息");
        await link.ExpectShownAsync("原消息");

        link.Select("test.chat", "test.news", "test.missing");
        await link.ExpectAppsAsync("un_sub", "test.mail");
        await link.ExpectAppsAsync("sub", "test.news", "test.missing");
        Assert.AreEqual("test.chat", link.Confirmations.Last().Single());
        link.Accept("test.mail");
        link.Post("test.mail", "已移除");
        link.Post("test.news", "尚未确认");
        link.Post("test.chat", "原消息");
        link.Post("test.chat", "继续接收");
        link.Results(("test.news", 1), ("test.missing", -20001), ("test.mail", 1));
        await link.ExpectAsync("query");
        link.Query("test.chat", "test.mail", "test.news", "test.missing");
        link.Post("test.missing", "未安装");
        link.Post("test.news", "已新增");
        await link.ExpectShownAsync("继续接收", "已新增");
        CollectionAssert.AreEqual(new[] { "test.chat", "test.news" }, link.Confirmations.Last().ToArray());

        link.Select("test.chat", "test.news", "test.missing", "test.other");
        await link.ExpectAppsAsync("sub", "test.other");
        link.Accept("test.other", -20001);
        link.Select("test.chat", "test.news", "test.missing", "test.other");
        link.Post("test.other", "全部新增项被拒绝");
        link.Post("test.chat", "旧订阅仍有效");
        await link.ExpectShownAsync("旧订阅仍有效");
        link.Select("test.chat", "test.news");
        await link.ExpectAppsAsync("un_sub", "test.missing", "test.other");
        await link.StopAsync();
        await link.ExpectAppsAsync("un_sub", "test.chat", "test.news");
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task OnlyCurrentBatchCanReportMissingAppsInSelectionOrder()
    {
        await using var link = new Link(packages: ["test.zulu", "test.chat", "test.alpha", "test.unknown"]);
        await link.NegotiateAsync();
        link.Results(("test.alpha", -20001), ("test.unknown", 0), ("test.chat", 1), ("test.zulu", -20001));
        await link.ExpectAsync("query");
        var initial = await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        CollectionAssert.AreEqual(new[] { "test.zulu", "test.alpha" }, initial.NotInstalled.ToArray());
        link.Query("test.chat", "test.alpha", "test.unknown");

        link.Select("test.chat", "test.news", "test.unknown", "test.zulu");
        await link.ExpectAppsAsync("un_sub", "test.alpha");
        await link.ExpectAppsAsync("sub", "test.news");
        var retained = await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.chat");
        Assert.AreEqual("test.zulu", retained.NotInstalled.Single());
        link.Accept("test.unknown", -20001);
        link.Results(("test.unknown", -20001), ("test.alpha", -20001), ("test.zulu", 1), ("test.news", -20001));
        var added = await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.chat");
        CollectionAssert.AreEqual(new[] { "test.news", "test.zulu" }, added.NotInstalled.ToArray());

        link.Select("test.chat", "test.alpha");
        await link.ExpectAppsAsync("un_sub", "test.news", "test.unknown", "test.zulu");
        await link.ExpectAppsAsync("sub", "test.alpha");
        var reselected = await link.ExpectReportAsync(NotificationPhase.Confirmed, 2, "test.chat");
        Assert.IsEmpty(reselected.NotInstalled);
        link.Accept("test.alpha", -20001);
        link.Post("test.chat", "同名旧回执不能标记重选项");
        await link.ExpectShownAsync("同名旧回执不能标记重选项");
        Assert.IsFalse(link.Reports.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task RetainedConfirmationIsReportedAgainForANewSelectionEvenWhenTheAdditionFails()
    {
        await using var link = new Link(packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        link.Select("test.chat", "test.missing");
        await link.ExpectAsync("query");
        await link.ExpectAppsAsync("sub", "test.missing");
        link.Accept("test.missing", -20001);
        link.Select("test.chat", "test.missing");
        link.Query("test.chat", "test.missing");
        link.Post("test.missing", "未安装");
        link.Post("test.chat", "保留");
        await link.ExpectShownAsync("保留");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.chat");
        var rejected = await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.chat");
        Assert.AreEqual("test.missing", rejected.NotInstalled.Single());
        Assert.IsFalse(link.Reports.Reader.TryPeek(out _));
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedReplacementOfTheOnlyConfirmedAppReportsTheFailure(bool timeout)
    {
        await using var link = new Link(retryMilliseconds: 100, packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        link.Query("test.chat");

        link.Select("test.news");
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        await link.ExpectAppsAsync("un_sub", "test.chat");
        await link.ExpectAppsAsync("sub", "test.news");
        if (timeout)
        {
            for (int i = 1; i < 5; i++) await link.ExpectAppsAsync("sub", "test.news");
        }
        else link.Accept("test.news", -20001);

        var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
        Assert.AreEqual(1, error.FailedSelectionVersion);
        StringAssert.Contains(error.Message, timeout ? "未响应" : "手机未安装所选应用");
        if (!timeout)
        {
            var rejected = await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
            Assert.AreEqual("test.news", rejected.NotInstalled.Single());
        }
        await link.ExpectAppsAsync("un_sub", "test.news");
        Assert.IsFalse(link.Reports.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task FailedReplacementWithAForwardingSourceCanStillReceiveAndChangeSelection()
    {
        await using var link = new Link(assistant: true, packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Query("test.chat");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");

        link.Select("test.news");
        await link.ExpectAppsAsync("un_sub", "test.chat");
        await link.ExpectAppsAsync("sub", "test.news");
        link.Accept("test.news", -20001);
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        var rejected = await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        Assert.AreEqual("test.news", rejected.NotInstalled.Single());
        link.Post("test.news", "未确认");
        link.Forward("one", "test.news", "独立转发");
        await link.ExpectShownAsync("独立转发");
        var forwarded = await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.news");
        Assert.IsEmpty(forwarded.NotInstalled);

        link.Select("test.mail");
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 2);
        await link.ExpectAppsAsync("un_sub", "test.news");
        await link.ExpectAppsAsync("sub", "test.mail");
        link.Accept("test.mail");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 2, "test.mail");
        await link.ExpectAsync("query");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RapidReselectionRequiresAQueryAfterTheNewSubscriptionAndPreservesVersions(bool timeout)
    {
        await using var link = new Link(retryMilliseconds: 100, packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");

        link.Select("test.news");
        link.Select("test.news");
        link.Select("test.chat");
        await link.ExpectAppsAsync("un_sub", "test.chat");
        await link.ExpectAppsAsync("sub", "test.news");
        await link.ExpectAppsAsync("un_sub", "test.news");
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 2);
        link.Accept("test.news");
        await link.ExpectAppsAsync("sub", "test.chat");
        link.Accept("test.chat");
        link.Post("test.chat", "可能是第一次订阅的回执");
        link.Query("test.chat");
        await link.ExpectAsync("query");
        link.Post("test.chat", "第一次的查询也不能确认重选");
        if (timeout)
        {
            var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
            Assert.AreEqual(2, error.FailedSelectionVersion);
            StringAssert.Contains(error.Message, "未响应");
            Assert.IsFalse(link.Shown.Reader.TryPeek(out _));
        }
        else
        {
            link.Query("test.chat");
            link.Post("test.chat", "重选已核对");
            await link.ExpectShownAsync("重选已核对");
            await link.ExpectReportAsync(NotificationPhase.Confirmed, 2, "test.chat");
            await link.StopAsync();
        }
        Assert.IsFalse(link.Reports.Reader.TryPeek(out _));
        await link.ExpectAppsAsync("un_sub", "test.chat");
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task UnansweredQueryKeepsOtherAppsAndCannotConfirmReselection(bool lateReply, bool queryAfterReselection)
    {
        await using var link = new Link(retryMilliseconds: 60);
        await link.NegotiateAsync();
        link.Results(("test.chat", 1), ("test.mail", 1));
        await link.ExpectAsync("query");
        if (queryAfterReselection) link.Query("test.chat", "test.mail");
        link.Select("test.mail");
        await link.ExpectAppsAsync("un_sub", "test.chat");
        link.Select("test.chat", "test.mail");
        await link.ExpectAppsAsync("sub", "test.chat");
        link.Accept("test.chat");
        if (queryAfterReselection) await link.ExpectAsync("query");
        link.Post("test.mail", "核对期间仍可收取");
        await link.ExpectShownAsync("核对期间仍可收取");

        // 让旧查询超过五个重试间隔，只有始终保留的 mail 可以继续接收。
        await Task.Delay(500);
        if (lateReply) link.Query("test.chat", "test.mail");
        link.Post("test.chat", "旧查询不能确认重选");
        link.Post("test.mail", "保留");
        await link.ExpectShownAsync("保留");
        Assert.AreEqual("test.mail", link.Confirmations.Last().Single());
        if (lateReply)
        {
            await link.ExpectAsync("query");
            link.Select("test.mail");
            await link.ExpectAppsAsync("un_sub", "test.chat");
            link.Select("test.chat", "test.mail");
            await link.ExpectAppsAsync("sub", "test.chat");
            link.Accept("test.chat");
            link.Query("test.chat", "test.mail");
            await link.ExpectAsync("query");
            link.Post("test.chat", "上次重选的核对不能沿用");
            link.Query("test.chat", "test.mail");
            link.Post("test.chat", "新查询已核对");
            await link.ExpectShownAsync("新查询已核对");
            await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat", "test.mail");
            for (int version = 1; version <= 4; version++)
                await link.ExpectReportAsync(NotificationPhase.Confirmed, version, "test.mail");
            await link.ExpectReportAsync(NotificationPhase.Confirmed, 4, "test.chat", "test.mail");
        }
        else
        {
            link.Select("test.chat");
            await link.ExpectAppsAsync("un_sub", "test.mail");
            var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
            Assert.AreEqual(3, error.FailedSelectionVersion);
            StringAssert.Contains(error.Message, "重新开启");
        }
    }

    [TestMethod]
    public async Task OldReselectionReplyDoesNotConsumeTheNewAppInTheSameBatch()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Results(("test.chat", 1), ("test.mail", 1));
        await link.ExpectAsync("query");
        link.Query("test.chat", "test.mail");
        link.Select("test.mail");
        await link.ExpectAppsAsync("un_sub", "test.chat");
        link.Select("test.chat", "test.mail", "test.news");
        await link.ExpectAppsAsync("sub", "test.chat", "test.news");
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Results(("test.chat", 1), ("test.news", 1));
        link.Post("test.chat", "重选待核对");
        link.Post("test.news", "同批新增");
        link.Post("test.mail", "持续保留");
        await link.ExpectShownAsync("同批新增", "持续保留");
        link.Query("test.chat", "test.mail");
        link.Post("test.chat", "核对成功");
        await link.ExpectShownAsync("核对成功");
    }

    [TestMethod]
    public async Task ExplicitRejectionWhileRecheckingOverridesAnEarlierSuccessForTheSameName()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Results(("test.chat", 1), ("test.mail", 1));
        await link.ExpectAsync("query");
        link.Query("test.chat", "test.mail");
        link.Select("test.mail");
        await link.ExpectAppsAsync("un_sub", "test.chat");
        link.Select("test.chat", "test.mail");
        await link.ExpectAppsAsync("sub", "test.chat");
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Accept("test.chat", -20001);
        link.Query("test.chat", "test.mail");
        link.Post("test.chat", "明确拒绝");
        link.Post("test.mail", "一直保留");
        await link.ExpectShownAsync("一直保留");
        Assert.AreEqual("test.mail", link.Confirmations.Last().Single());
    }

    [TestMethod]
    public async Task DelayedQueryOnlyNarrowsContinuouslySelectedAppsAndRefreshesOnce()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Results(("test.chat", 1), ("test.mail", 1));
        await link.ExpectAsync("query");
        link.Select("test.mail");
        await link.ExpectAppsAsync("un_sub", "test.chat");
        link.Select("test.mail", "test.chat", "test.news");
        await link.ExpectAppsAsync("sub", "test.chat", "test.news");
        link.Results(("test.chat", 1), ("test.news", 1));
        link.Query();
        await link.ExpectAsync("query");
        link.Post("test.mail", "持续选择的应用已被撤销");
        link.Post("test.chat", "尚未核对重选的应用");
        link.Post("test.news", "新增");
        link.Query("test.chat", "test.mail");
        link.Post("test.news", "新查询已撤销");
        link.Post("test.mail", "查询不能重新授权");
        link.Post("test.chat", "保留");
        await link.ExpectShownAsync("新增", "保留");
        Assert.AreEqual("test.chat", link.Confirmations.Last().Single());
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task ChangesDuringHandshakeAndPendingSubscriptionUseTheLatestSelection()
    {
        await using var link = new Link();
        await link.ExpectAsync("exc_key");
        link.Select("test.chat", "test.news");
        link.Key(73);
        await link.ExpectAsync("ack_key");
        await link.ExpectAppsAsync("sub", "test.chat", "test.news");
        link.Select("test.news", "test.skipped");
        await link.ExpectAppsAsync("un_sub", "test.chat");
        link.Select("test.news", "test.chat", "test.other");
        link.Results(("test.chat", 1), ("test.news", 1));
        await link.ExpectAsync("query");
        await link.ExpectAppsAsync("sub", "test.chat", "test.other");
        link.Post("test.chat", "旧回执不能确认重新选择的包");
        link.Post("test.news", "保留");
        await link.ExpectShownAsync("保留");
        Assert.AreEqual("test.news", link.Confirmations.Single().Single());
        link.Query("test.news");
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Query("test.news", "test.chat");
        link.Post("test.chat", "重新确认");
        await link.ExpectShownAsync("重新确认");
        await link.StopAsync();
        await link.ExpectAppsAsync("un_sub", "test.news", "test.chat", "test.other");
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task PermissionRetryUsesCurrentPackagesAndDropsRemovedApps()
    {
        await using var link = new Link(retryMilliseconds: 150);
        await link.NegotiateAsync();
        link.Reject(-2);
        await link.ExpectReportAsync(NotificationPhase.AwaitingPermission, 0);
        link.Select("test.chat", "test.news");
        await link.ExpectAppsAsync("un_sub", "test.mail");
        await link.ExpectAsync("ack_key");
        await link.ExpectAppsAsync("sub", "test.chat", "test.news");
        link.Results(("test.chat", 1), ("test.news", 1));
        await link.ExpectAsync("query");
        link.Post("test.mail", "已移除");
        link.Post("test.news", "已授权");
        await link.ExpectShownAsync("已授权");
        CollectionAssert.AreEqual(new[] { "test.chat", "test.news" }, link.Confirmations.Single().ToArray());
    }

    [TestMethod]
    public async Task ExpandedPermissionRetryClearsMissingHintsForResubmittedApps()
    {
        await using var link = new Link(retryMilliseconds: 150, packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Select("test.chat", "test.news");
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        link.Accept("test.chat", -20001);
        await link.ExpectAppsAsync("sub", "test.news");
        var first = await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        Assert.AreEqual("test.chat", first.NotInstalled.Single());

        link.Reject(-2);
        await link.ExpectReportAsync(NotificationPhase.AwaitingPermission, 1);
        await link.ExpectAsync("ack_key");
        await link.ExpectAppsAsync("sub", "test.chat", "test.news");
        link.Accept("test.chat", -20001); // 第一批的迟到回执不能重新标记，也不能提前结束扩批。
        link.Accept("test.news");
        await link.ExpectAsync("query");
        var retry = await link.ExpectReportAsync(NotificationPhase.AwaitingPermission, 1);
        Assert.IsEmpty(retry.NotInstalled);
        var delayed = await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        Assert.IsEmpty(delayed.NotInstalled);
        var confirmed = await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.news");
        Assert.IsEmpty(confirmed.NotInstalled);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(-20001)]
    public async Task OldPermissionReplyDoesNotConsumeAppsAddedDuringThePrompt(int currentChatResult)
    {
        await using var link = new Link(retryMilliseconds: 100, packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Reject(-2);
        await link.ExpectAsync("ack_key");
        await link.ExpectAppsAsync("sub", "test.chat");
        link.Select("test.chat", "test.news");
        await link.ExpectAsync("ack_key");
        await link.ExpectAppsAsync("sub", "test.chat", "test.news");
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Results(("test.chat", currentChatResult), ("test.news", 1));
        link.Post("test.chat", "原应用");
        link.Post("test.news", "新增已确认");
        if (currentChatResult == 1) await link.ExpectShownAsync("原应用");
        await link.ExpectShownAsync("新增已确认");
        string[] expected = currentChatResult == 1 ? ["test.chat", "test.news"] : ["test.news"];
        CollectionAssert.AreEqual(expected, link.Confirmations.Last().ToArray());
        await link.ExpectReportAsync(NotificationPhase.AwaitingPermission, 0);
        await link.ExpectReportAsync(NotificationPhase.AwaitingPermission, 1);
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.chat");
        if (currentChatResult == -20001) await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        var current = await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, expected);
        string[] missing = currentChatResult == -20001 ? ["test.chat"] : [];
        CollectionAssert.AreEqual(missing, current.NotInstalled.ToArray());
    }

    [TestMethod]
    public async Task ADeferredPermissionRetryCannotSubmitAnAppRemovedBeforeItsFirstSend()
    {
        await using var link = new Link(assistant: true, retryMilliseconds: 100, packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Forward("first", "test.chat", "独立转发暂停重试");
        await link.ExpectShownAsync("独立转发暂停重试");
        link.Reject(-2);
        link.Select("test.chat", "test.skipped");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.chat");
        await Task.Delay(180);

        link.Select("test.chat", "test.mail");
        link.Forward("second", "test.mail", "第二个来源应用");
        await link.ExpectShownAsync("第二个来源应用");
        link.Select("test.news");
        await link.ExpectAppsAsync("un_sub", "test.chat");
        await link.ExpectAppsAsync("sub", "test.news");
        await link.StopAsync();
        await link.ExpectAppsAsync("un_sub", "test.news");
    }

    [TestMethod]
    public async Task IncrementalTimeoutKeepsOldAppsAndAdvancesToQueuedChanges()
    {
        await using var link = new Link(retryMilliseconds: 100);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Query("test.chat");
        link.Select("test.chat", "test.mail", "test.silent");
        for (int i = 0; i < 5; i++) await link.ExpectAppsAsync("sub", "test.silent");
        link.Select("test.chat", "test.mail", "test.silent", "test.next");
        await link.ExpectAppsAsync("sub", "test.next");
        link.Accept("test.silent");
        link.Post("test.silent", "迟到回执");
        link.Post("test.chat", "旧应用");
        link.Accept("test.next");
        await link.ExpectAsync("query");
        link.Post("test.next", "新应用");
        await link.ExpectShownAsync("旧应用", "新应用");
        CollectionAssert.AreEqual(new[] { "test.chat", "test.next" }, link.Confirmations.Last().ToArray());
    }

    [TestMethod]
    public async Task ShutdownIncludesPendingAddsAndExcludesAlreadyRemovedApps()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Select("test.news", "test.other");
        await link.ExpectAppsAsync("un_sub", "test.chat", "test.mail");
        await link.ExpectAppsAsync("sub", "test.news", "test.other");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        link.Query();
        link.Post("test.chat", "已删除");
        link.Select("test.other", "test.queued");
        await link.ExpectAppsAsync("un_sub", "test.news");
        await link.StopAsync();
        await link.ExpectAppsAsync("un_sub", "test.other");
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
        Assert.IsFalse(link.Shown.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task IndependentForwardsOverrideMissingResultsBeforeAndAfterPassiveFallback()
    {
        await using var link = new Link(assistant: true);
        await link.NegotiateAsync();
        link.CastChat(65);
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        link.Results(("test.chat", -20001), ("test.mail", -20001));
        var passive = await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        Assert.AreEqual("test.mail", passive.NotInstalled.Single());
        link.Forward("mail", "test.mail", "邮件");
        var forwarded = await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat", "test.mail");
        Assert.IsEmpty(forwarded.NotInstalled);
        await link.ExpectShownAsync("A", "邮件");
    }

    [TestMethod]
    public async Task PassiveSelectionShrinksBothSourcesWithoutReplayingOrRestartingNegotiation()
    {
        await using var link = new Link(assistant: true);
        await link.ExpectAsync("exc_key");
        link.CastChat(65);
        link.Forward("mail", "test.mail", "邮件");
        await link.ExpectShownAsync("A", "邮件");
        link.Select("test.other");
        link.CastChat(66);
        link.Forward("removed", "test.mail", "已移除");
        link.Forward("other", "test.other", "其他");
        await link.ExpectShownAsync("其他");
        Assert.AreEqual("test.other", link.Confirmations.Last().Single());
        link.Select("test.chat", "test.mail", "test.other");
        link.Forward("mail", "test.mail", "重放");
        link.CastChat(65);
        link.Forward("next", "test.other", "仍然只有其他");
        await link.ExpectShownAsync("仍然只有其他");
        Assert.AreEqual("test.other", link.Confirmations.Last().Single());
        link.CastChat(67);
        await link.ExpectShownAsync("C");
        CollectionAssert.AreEqual(new[] { "test.chat", "test.other" }, link.Confirmations.Last().ToArray());
        await link.StopAsync();
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task PassiveReselectionAfterRevocationOnlyUnsubscribesPreviouslySubmittedPackages()
    {
        await using var link = new Link(assistant: true);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        link.Send(new { className = "query_callback", methodName = "result", data = new { code = -2 } });
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 0);
        link.Select("test.mail", "test.news");
        await link.ExpectAppsAsync("un_sub", "test.chat");
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        link.Key(73);
        link.Accept("test.news");
        link.Post("test.news", "被动模式不能恢复 MiLink");
        link.Forward("removed", "test.chat", "已移除");
        link.Forward("one", "test.news", "实际转发");
        await link.ExpectShownAsync("实际转发");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.news");
        await link.StopAsync();
        await link.ExpectAppsAsync("un_sub", "test.mail");
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(-2)]
    public async Task DeviceRevocationAfterRemovingAPendingAdditionStillStopsMiLink(int code)
    {
        await using var link = new Link(assistant: true);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Query("test.chat");
        link.Forward("first", "test.mail", "独立来源");
        await link.ExpectShownAsync("独立来源");
        link.Select("test.chat", "test.mail", "test.news");
        await link.ExpectAppsAsync("sub", "test.news");
        link.Select("test.chat", "test.mail");
        await link.ExpectAppsAsync("un_sub", "test.news");
        link.Reject(code);
        link.Post("test.chat", "设备授权已取消");
        link.Forward("next", "test.mail", "独立来源仍有效");
        await link.ExpectShownAsync("独立来源仍有效");
        Assert.AreEqual("test.mail", link.Confirmations.Last().Single());
    }

    [TestMethod]
    public async Task DeviceRevocationDuringRemovalOverridesSuccessfulItemResult()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Results(("test.chat", 1), ("test.mail", 1));
        await link.ExpectAsync("query");
        link.Query("test.chat", "test.mail");
        link.Select("test.chat");
        await link.ExpectAppsAsync("un_sub", "test.mail");
        link.Send(new
        {
            className = "un_sub_callback", methodName = "result",
            data = new { code = -2, result = new[] { new { appInfo = new { packageName = "test.mail" }, resultCode = 1 } } }
        });
        link.Post("test.chat", "设备已撤销授权");
        var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
        Assert.IsNull(error.FailedSelectionVersion);
        await link.ExpectAppsAsync("un_sub", "test.chat");
        Assert.IsFalse(link.Shown.Reader.TryPeek(out _));
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(-2)]
    public async Task DeviceRevocationDuringAdditionDropsMiLinkButKeepsIndependentForwards(int code)
    {
        await using var link = new Link(assistant: true);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Forward("mail", "test.mail", "独立来源");
        link.Select("test.chat", "test.mail", "test.news");
        await link.ExpectAppsAsync("sub", "test.news");
        link.Reject(code);
        link.Accept("test.news");
        link.Post("test.chat", "已撤销");
        link.Post("test.news", "未生效");
        link.Forward("second", "test.mail", "仍可转发");
        await link.ExpectShownAsync("独立来源", "仍可转发");
        Assert.AreEqual("test.mail", link.Confirmations.Last().Single());
        await link.StopAsync();
        await link.ExpectAppsAsync("un_sub", "test.chat", "test.mail", "test.news");
    }

    [TestMethod]
    public async Task DuplicateKeyAndSubscriptionRepliesDoNotReplayPostsOrBroadenAccess()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Key(73);
        await link.ExpectAsync("ack_key");
        link.Key(74);
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Accept("test.mail");
        link.Post("test.mail", "不能扩权");
        link.Send(new { className = "query_callback", methodName = "result",
            data = new { code = 1, result = new[] { new { packageName = "test.chat" } } } });
        link.Post("test.chat", "你好");
        link.Post("test.chat", "你好");
        link.Post("test.chat", "更新");
        await link.ExpectShownAsync("你好", "更新");
        Assert.AreEqual(1, link.Confirmations.Count);
        Assert.AreEqual("test.chat", link.Confirmations.Single().Single());
        await link.StopAsync();
        await link.ExpectAsync("un_sub");
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
    }

    [TestMethod]
    public async Task PartialQueryRevocationRetainsOnlyConfirmedAppsAndIndependentForwards()
    {
        await using var link = new Link(assistant: true);
        await link.NegotiateAsync();
        link.Send(new
        {
            className = "sub_callback", methodName = "result",
            data = new { code = 1, result = new[] { "test.chat", "test.mail" }
                .Select(packageName => new { appInfo = new { packageName }, resultCode = 1 }) }
        });
        await link.ExpectAsync("query");
        link.Send(new { className = "query_callback", methodName = "result",
            data = new { code = 1, result = new[] { new { packageName = "test.mail" } } } });
        link.Post("test.chat", "已撤销");
        link.Post("test.mail", "未撤销");
        link.Forward("other", "test.chat", "小爱转发");
        link.Send(new { className = "query_callback", methodName = "result", data = new { code = -2 } });
        link.Post("test.mail", "撤销全部");
        link.Forward("again", "test.chat", "仍可转发");
        await link.ExpectShownAsync("未撤销", "小爱转发", "仍可转发");
        await link.StopAsync();
        Assert.AreEqual(4, link.Confirmations.Count);
        Assert.AreEqual(2, link.Confirmations[0].Count);
        Assert.AreEqual("test.mail", link.Confirmations[1].Single());
        Assert.AreEqual(2, link.Confirmations[2].Count);
        Assert.AreEqual("test.chat", link.Confirmations[3].Single());
    }

    [TestMethod]
    public async Task ForwardAfterSubStopsRetriesButAllowsItsReplyAndUnsubscribe()
    {
        await using var link = new Link(assistant: true, retryMilliseconds: 150);
        await link.NegotiateAsync();
        link.Forward("one", "test.chat", "首条");
        await link.ExpectShownAsync("首条");
        using var quiet = new CancellationTokenSource(350);
        await Assert.ThrowsAsync<OperationCanceledException>(() => link.Sent.Reader.ReadAsync(quiet.Token).AsTask());
        link.Accept("test.mail");
        await link.ExpectAsync("query");
        link.Post("test.mail", "邮件");
        await link.ExpectShownAsync("邮件");
        await link.StopAsync();
        await link.ExpectAsync("un_sub");
    }

    [TestMethod]
    public async Task PermissionHintsAndServicePresenceAreNotConfirmations()
    {
        await using var link = new Link(assistant: true);
        await link.ExpectAsync("exc_key");
        link.Send(new { className = "key_callback", methodName = "error", data = new { code = -1 } });
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 0);
        link.Forward("hint", "test.mail", "授权", method: "notif.forward.permissionHint");
        await link.ExpectReportAsync(NotificationPhase.AwaitingPermission, 0);
        Assert.IsEmpty(link.Confirmations);
        Assert.IsFalse(link.Shown.Reader.TryPeek(out _));
        link.Forward("one", "test.chat", "首条");
        link.Forward("one", "test.mail", "重复 mid 不确认其他应用");
        link.Forward("two", "test.chat", "第二条");
        await link.ExpectShownAsync("首条", "第二条");
        Assert.AreEqual("test.chat", link.Confirmations.Single().Single());
    }

    [TestMethod]
    public async Task CastAndAssistantCoalesceTheSameUpdateAndEraseTheConsumedPayload()
    {
        await using var link = new Link(assistant: true);
        await link.ExpectAsync("exc_key");
        var payload = Convert.FromHexString("0A0B746573742E636861747E313A0141");
        link.Inbox.Writer.TryWrite(new(payload, IsCast: true));
        link.Forward("one", "test.chat", "A");
        link.Forward("two", "test.chat", "B");
        await link.ExpectShownAsync("A", "B");
        Assert.IsTrue(payload.All(value => value == 0));
        Assert.AreEqual("test.chat", link.Confirmations.Single().Single());
    }

    [TestMethod]
    public async Task UnversionedPostsCanReturnToPreviousContentEvenAcrossChannels()
    {
        await using var link = new Link(assistant: true);
        await link.ExpectAsync("exc_key");
        link.CastChat(65);
        link.CastChat(65);
        link.Forward("first", "test.chat", "A");
        link.CastChat(66);
        link.CastChat(65);
        link.Forward("first", "test.chat", "迟到的重发");
        link.Forward("", "test.chat", "C");
        link.Forward("", "test.chat", "C");
        link.Forward("", "test.chat", "D");
        link.Forward("", "test.chat", "C");
        link.Forward("last", "test.chat", "完成");
        await link.ExpectShownAsync("A", "B", "A", "C", "D", "C", "完成");
    }

    [TestMethod]
    public async Task MalformedPacketsAreIsolatedAndRawPayloadsAreCleared()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        byte[][] invalid =
        [
            [0xff, 0xff],
            "{"u8.ToArray(),
            """{"className":"noti_post","className":"noti_trans"}"""u8.ToArray(),
            """{"className":"\uD800","methodName":"trans"}"""u8.ToArray(),
            """{"className":"noti_post","methodName":"trans","data":{"message":{"packageName":"test.chat","notificationId":2,"title":"\uD800"}}}"""u8.ToArray(),
            """{"className":"noti_post","methodName":"trans","data":{"message":{"packageName":"test.chat","notificationId":2,"title":"bad","timestamp":"\uDFFF"}}}"""u8.ToArray()
        ];
        foreach (var data in invalid) link.Inbox.Writer.TryWrite(new(data));
        link.Post("test.chat", "后续消息");
        await link.ExpectShownAsync("后续消息");
        Assert.IsTrue(invalid.All(packet => packet.All(b => b == 0)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OldQueriesCannotInvalidateANewNegotiation(bool beforeKey)
    {
        await using var link = new Link(packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        link.Select("test.chat", "test.news");
        await link.ExpectAppsAsync("sub", "test.news");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.chat");
        link.Reject(-3);
        await link.ExpectAsync("exc_key");
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        if (beforeKey)
            link.Send(new { className = "query_callback", methodName = "result", data = new { code = -3 } });
        link.Key(91);
        await link.ExpectAsync("ack_key");
        await link.ExpectAppsAsync("sub", "test.chat", "test.news");
        link.Accept("test.news");
        if (!beforeKey) link.Query("test.chat");
        await link.ExpectAsync("query");
        Assert.IsFalse(link.Reports.Reader.TryPeek(out _));
        link.Query("test.news");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.news");
        link.Query("test.chat");
        link.Post("test.chat", "旧查询不能授权");
        link.Post("test.news", "新订阅");
        await link.ExpectShownAsync("新订阅");
        await link.StopAsync();
        await link.ExpectAppsAsync("un_sub", "test.chat", "test.news");
    }

    [TestMethod]
    public async Task RenegotiationDropsMissingAppsAndIgnoresAmbiguousOldResults()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Results(("test.chat", 1), ("test.mail", -20001));
        await link.ExpectAsync("query");
        var initial = await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        Assert.AreEqual("test.mail", initial.NotInstalled.Single());
        link.Send(new { className = "query_callback", methodName = "result", data = new { code = -3 } });
        await link.NegotiateAsync();
        var reset = await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 0);
        Assert.IsEmpty(reset.NotInstalled);
        link.Accept("test.mail", -20001);
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Query("test.chat");
        var current = await link.ExpectReportAsync(NotificationPhase.Confirmed, 0, "test.chat");
        Assert.IsEmpty(current.NotInstalled);
    }

    [TestMethod]
    public async Task DelayedSuccessAfterRenegotiationCannotOverrideTheNewRejection()
    {
        await using var link = new Link(retryMilliseconds: 150, packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Query("test.chat");
        link.Select("test.chat", "test.news");
        await link.ExpectAppsAsync("sub", "test.news");
        await link.ExpectAppsAsync("sub", "test.news");
        link.Reject(-3);
        await link.ExpectAsync("exc_key");
        link.Key(91);
        await link.ExpectAsync("ack_key");
        await link.ExpectAppsAsync("sub", "test.chat", "test.news");
        link.Accept("test.news");
        await link.ExpectAsync("query");
        Assert.IsFalse(link.Confirmations.Any(apps => apps.Contains("test.news")));
        link.Post("test.news", "旧订阅的迟到成功");
        link.Results(("test.chat", 1), ("test.news", -20001));
        link.Query("test.news", "test.chat");
        await link.ExpectAsync("query");
        link.Query("test.chat", "test.news");
        link.Post("test.news", "新回执已拒绝");
        link.Post("test.chat", "新协商已核对");
        await link.ExpectShownAsync("新协商已核对");
        Assert.AreEqual("test.chat", link.Confirmations.Last().Single());
    }

    [TestMethod]
    public async Task MissingKeyRenegotiatesAndRevocationEndsTheSubscription()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Reject(-3);
        await link.ExpectAsync("exc_key");
        link.Accept("test.chat");
        link.Post("test.chat", "过期订阅");
        link.Key(91);
        var ack = await link.ExpectAsync("ack_key");
        Assert.AreEqual(91, ack.GetProperty("data").GetProperty("enc_number").GetInt32());
        await link.ExpectAsync("sub");
        link.Accept("test.mail");
        await link.ExpectAsync("query");
        link.Query("test.mail");
        link.Send(new { className = "query_callback", methodName = "result", data = new { code = -2 } });
        link.Post("test.mail", "权限已撤销");
        var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
        Assert.IsNull(error.FailedSelectionVersion);
        await link.ExpectAsync("un_sub");
        Assert.AreEqual("test.mail", link.Confirmations.Single().Single());
        Assert.IsFalse(link.Shown.Reader.TryPeek(out _));
    }

    [TestMethod]
    [DataRow(-1, null)]
    [DataRow(-20001, 0)]
    public async Task DisabledOrUninstalledApplicationsAreNotConfirmed(int code, int? failedVersion)
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        if (code == -1) link.Reject(code);
        else link.Accept("test.chat", code);
        var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
        Assert.AreEqual(failedVersion, error.FailedSelectionVersion);
        await link.ExpectAsync("un_sub");
        Assert.IsEmpty(link.Confirmations);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MissingAppFailureRequiresAnExplicitResultForEverySelection(bool allMissing)
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        if (allMissing) link.Results(("test.chat", -20001), ("test.mail", -20001));
        else link.Accept("test.chat", -20001);
        var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
        Assert.AreEqual(0, error.FailedSelectionVersion);
        StringAssert.Contains(error.Message, allMissing ? "手机未安装所选应用" : "未确认");
        var failed = await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 0);
        string[] expected = allMissing ? ["test.chat", "test.mail"] : ["test.chat"];
        CollectionAssert.AreEqual(expected, failed.NotInstalled.ToArray());
    }

    [TestMethod]
    public async Task QueryRemovingTheLastConfirmedAppFailsOnlyTheCurrentSelection()
    {
        await using var link = new Link();
        await link.NegotiateAsync();
        link.Accept("test.chat");
        await link.ExpectAsync("query");
        link.Select("test.chat");
        await link.ExpectAppsAsync("un_sub", "test.mail");
        link.Query();
        var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
        Assert.AreEqual(1, error.FailedSelectionVersion);
    }

    [TestMethod]
    public async Task PendingConsentRetriesAndCanBeCancelled()
    {
        await using var link = new Link(retryMilliseconds: 100);
        await link.NegotiateAsync();
        link.Reject(-2);
        await link.ExpectAsync("ack_key");
        await link.ExpectAsync("sub");
        await link.StopAsync();
        await link.ExpectAsync("un_sub");
        Assert.IsEmpty(link.Confirmations);
    }

    [TestMethod]
    public async Task InitialPermissionTimeoutIsIndependentOfTheSelection()
    {
        await using var link = new Link(retryMilliseconds: 25);
        await link.NegotiateAsync();
        link.Reject(-2);
        await link.ExpectReportAsync(NotificationPhase.AwaitingPermission, 0);
        link.Select("test.chat");
        var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
        Assert.IsNull(error.FailedSelectionVersion);
        StringAssert.Contains(error.Message, "授权");
    }

    [TestMethod]
    public async Task PermissionTimeoutClearsThePromptWhenFallingBackToIndependentForwards()
    {
        await using var link = new Link(assistant: true, retryMilliseconds: 25, packages: ["test.chat"]);
        await link.NegotiateAsync();
        link.Reject(-2);
        await link.ExpectReportAsync(NotificationPhase.AwaitingPermission, 0);
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 0);
        link.Select("test.mail");
        await link.ExpectReportAsync(NotificationPhase.AwaitingForward, 1);
        link.Forward("hint", "test.mail", "授权", method: "notif.forward.permissionHint");
        await link.ExpectReportAsync(NotificationPhase.AwaitingPermission, 1);
        link.Forward("first", "test.mail", "独立转发");
        await link.ExpectShownAsync("独立转发");
        await link.ExpectReportAsync(NotificationPhase.Confirmed, 1, "test.mail");
    }

    [TestMethod]
    public async Task NoPeerResponseEndsAfterBoundedAttempts()
    {
        await using var link = new Link(retryMilliseconds: 10);
        var error = await Assert.ThrowsAsync<NotificationUnavailableException>(() => link.Work.WaitAsync(Limit));
        Assert.IsNull(error.FailedSelectionVersion);
        for (int i = 0; i < 5; i++) await link.ExpectAsync("exc_key");
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
        Assert.IsEmpty(link.Confirmations);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AssistantForwardsIndependentlyOfMiLinkWithPerApplicationConsent(bool refused)
    {
        await using var link = new Link(assistant: true);
        await link.ExpectAsync("exc_key");
        if (refused) link.Send(new { className = "key_callback", methodName = "error", data = new { code = -1 } });
        link.Forward("wrong-connection", "test.mail", "错误来源", "v1:0:other");
        link.Forward("filtered", "test.other", "未选择");
        link.Forward("hint", "test.mail", "权限提示", method: "notif.forward.permissionHint");
        link.Forward("one", "test.chat", "首条");
        link.Forward("one", "test.chat", "重复 mid");
        link.Forward("two", "test.mail", "邮件");
        await link.ExpectShownAsync("首条", "邮件");
        await link.StopAsync();
        Assert.AreEqual(2, link.Confirmations.Count);
        Assert.AreEqual("test.chat", link.Confirmations[0].Single());
        CollectionAssert.AreEqual(new[] { "test.chat", "test.mail" }, link.Confirmations[1].ToArray());
        Assert.IsFalse(link.Sent.Reader.TryPeek(out _));
    }

    private sealed class Link : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        public Channel<XiaomiNotifications.Packet> Inbox { get; } = Channel.CreateUnbounded<XiaomiNotifications.Packet>();
        public Channel<JsonElement> Sent { get; } = Channel.CreateUnbounded<JsonElement>();
        public Channel<PhoneNotification> Shown { get; } = Channel.CreateUnbounded<PhoneNotification>();
        public Channel<NotificationSubscription> Reports { get; } = Channel.CreateUnbounded<NotificationSubscription>();
        public List<IReadOnlyList<string>> Confirmations { get; } = [];
        public Task Work { get; }

        public Link(bool assistant = false, int retryMilliseconds = 3000, string[]? packages = null)
        {
            var session = new XiaomiNotifications(Peer, Local, packages ?? ["test.chat", "test.mail"],
                (bytes, token) => Sent.Writer.WriteAsync(JsonSerializer.Deserialize<JsonElement>(bytes), token).AsTask(),
                state =>
                {
                    if (state.Phase == NotificationPhase.Confirmed) Confirmations.Add(state.Packages);
                    Reports.Writer.TryWrite(state);
                }, post => Shown.Writer.TryWrite(post))
            {
                RetryInterval = TimeSpan.FromMilliseconds(retryMilliseconds)
            };
            Work = session.RunAsync(Inbox.Reader, () => assistant ? Phone : null, _stop.Token);
        }

        public void Send(object message, string? address = null) =>
            Inbox.Writer.TryWrite(new(JsonSerializer.SerializeToUtf8Bytes(message), address));

        public void Select(params string[] packages) =>
            Inbox.Writer.TryWrite(new([], Selection: packages));

        public void CastChat(byte value) => Inbox.Writer.TryWrite(new(
            [.. Convert.FromHexString("0A0B746573742E636861747E313A01"), value], IsCast: true));

        public void Query(params string[] packages) => Send(new
        {
            className = "query_callback", methodName = "result",
            data = new { code = 1, result = packages.Select(packageName => new { packageName }) }
        });

        public void Key(int number) => Send(new
        {
            className = "key_callback", methodName = "success",
            data = new { result = new { encryptionKey = Convert.ToBase64String(new byte[32]), encryptionNumber = number } }
        });

        public void Reject(int code) =>
            Send(new { className = "sub_callback", methodName = "result", data = new { code } });

        public void Accept(string packageName, int resultCode = 1) => Results((packageName, resultCode));

        public void Results(params (string packageName, int resultCode)[] decisions) => Send(new
        {
            className = "sub_callback", methodName = "result",
            data = new { code = 1, result = decisions.Select(item => new { appInfo = new { item.packageName }, item.resultCode }) }
        });

        public void Post(string packageName, string content) => Send(new
        {
            className = "noti_post", methodName = "trans",
            data = new { message = new { packageName, notificationId = 1, content, timestamp = "1234" } }
        });

        public void Forward(string mid, string packageName, string content, string address = Phone,
            string method = "notif.forward") => Send(new
        {
            linkType = "a2a-task", fromDevice = Phone, toDevices = new[] { XiaomiAssistantProtocol.LocalId(Local) }, mid,
            envelope = new
            {
                jsonrpc = "2.0", method = "rpc/call",
                @params = new
                {
                    rpccallMethod = method,
                    rpccallParams = new { sourceDeviceId = Phone, notification = new { packageName, content, notificationId = 1 } }
                }
            }
        }, address);

        public async Task<JsonElement> ExpectAsync(string method)
        {
            var message = await Sent.Reader.ReadAsync().AsTask().WaitAsync(Limit);
            Assert.AreEqual("noti_trans", message.GetProperty("className").GetString());
            Assert.AreEqual(method, message.GetProperty("methodName").GetString());
            return message;
        }

        public async Task NegotiateAsync()
        {
            await ExpectAsync("exc_key");
            Key(73);
            await ExpectAsync("ack_key");
            await ExpectAsync("sub");
        }

        public async Task ExpectAppsAsync(string method, params string[] packages)
        {
            var message = await ExpectAsync(method);
            var apps = message.GetProperty("data").GetProperty("app_list").EnumerateArray()
                .Select(item => item.GetProperty("packageName").GetString()).ToArray();
            CollectionAssert.AreEquivalent(packages, apps);
        }

        public async Task<NotificationSubscription> ExpectReportAsync(NotificationPhase phase, int version, params string[] packages)
        {
            var report = await Reports.Reader.ReadAsync().AsTask().WaitAsync(Limit);
            Assert.AreEqual(phase, report.Phase);
            Assert.AreEqual(version, report.SelectionVersion);
            CollectionAssert.AreEqual(packages, report.Packages.ToArray());
            return report;
        }

        public async Task ExpectShownAsync(params string[] contents)
        {
            foreach (var text in contents)
                Assert.AreEqual(text, (await Shown.Reader.ReadAsync().AsTask().WaitAsync(Limit)).Content);
        }

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => Work.WaitAsync(Limit));
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Work.WaitAsync(Limit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stop.Dispose();
        }
    }
}
