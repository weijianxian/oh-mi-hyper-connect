// SPDX-License-Identifier: GPL-2.0-only
// 2026-12-25，离线验证改编自 GeekFusion/nekodrop 90d1c6c 的小米账号流程。
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Web;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.Transfer;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class AccountTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("OhMyHyperConnect-Account-");
    private readonly OfflineXiaomi _server = new();
    private int _displayCount;

    private XiaomiAccountService CreateService() => new(_directory.FullName, _server.CreateHandler);

    private Task DisplayAsync(ReadOnlyMemory<byte> image)
    {
        Assert.IsTrue(image.Span.SequenceEqual("offline-qr"u8));
        Assert.IsFalse(_directory.EnumerateFiles("*.png", SearchOption.AllDirectories).Any());
        _displayCount++;
        return Task.CompletedTask;
    }

    [TestMethod]
    public async Task OneScanCreatesTwoIndependentIdentitiesAndRestoresWithoutNetwork()
    {
        var service = CreateService();
        Assert.IsFalse(await service.RestoreAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.OpenAsync(true, default));
        Assert.AreEqual(0, _server.Requests);

        await service.SignInAsync(DisplayAsync, default);
        Assert.AreEqual(1, _displayCount);
        CollectionAssert.AreEqual(new[] { 4, 21 }, _server.RegisteredTypes);
        var file = _directory.GetFiles().Single();
        var encrypted = await File.ReadAllBytesAsync(file.FullName);
        var clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        using var session = JsonDocument.Parse(clear);
        Assert.AreEqual("123456", session.RootElement.GetProperty("Uid").GetString());
        Assert.AreEqual(-1, clear.AsSpan().IndexOf("offline-token"u8));
        Assert.AreEqual(-1, clear.AsSpan().IndexOf("offline-qr"u8));

        var restored = new XiaomiAccountService(_directory.FullName,
            _ => throw new AssertFailedException("离线恢复、打开与登出均不应创建 HTTP 客户端。"));
        Assert.IsTrue(await restored.RestoreAsync(default));
        using var sender = await restored.OpenAsync(false, default);
        using var receiver = await restored.OpenAsync(true, default);
        Assert.AreEqual(4, sender.DeviceType);
        Assert.AreEqual(21, receiver.DeviceType);
        Assert.AreEqual("123456", sender.Uid);
        Assert.AreEqual(sender.Uid, receiver.Uid);
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData("123456"u8)), sender.AccountId);
        Assert.AreEqual(sender.AccountId, receiver.AccountId);
        Assert.AreNotEqual(sender.FullId, receiver.FullId);
        Assert.AreEqual(sender.FullId[..8], sender.ShortId);
        Assert.AreEqual(receiver.ShortId, XiaomiLyraAccount.ShortIdForCertificate(receiver.Cert3));
        Assert.AreSame(receiver.Cert3, sender.ValidatePeerCertificate(
            receiver.Cert3, 21, receiver.ShortId.ToLowerInvariant()));
        Assert.AreEqual(_directory.FullName, Path.GetDirectoryName(sender.Directory));
        Assert.AreEqual(-1, encrypted.AsSpan().IndexOf(sender.Key.ExportPkcs8PrivateKey()));

        restored.SignOut();
        restored.SignOut();
        Assert.IsFalse(await restored.RestoreAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restored.OpenAsync(false, default));
        Assert.IsEmpty(_directory.GetFiles());
    }

    [TestMethod]
    public async Task DeviceCacheRestoresOrderedOpaqueIdsAndSelectionIndependentlyOfSession()
    {
        var service = CreateService();
        IDeviceCache cache = service;
        RememberedDevice[] devices =
        [
            new("phone-B", "我的手机", ClipboardEnabled: true, NotificationsEnabled: true,
                NotificationPackages: ["test.mail", "test.chat"]),
            new(new string('Z', 64), "平板"),
            new("phone-b", "我的手机", NotificationPackages: ["test.calendar"])
        ];
        var snapshot = new DeviceCacheSnapshot(devices, devices[1].StableId);
        Assert.IsNull(await cache.LoadDevicesAsync(default));
        await cache.SaveDevicesAsync(snapshot, default);
        Assert.IsEmpty(_directory.GetFiles());

        await service.SignInAsync(DisplayAsync, default);
        Assert.IsNull(await cache.LoadDevicesAsync(default));
        var sessionPath = Path.Combine(_directory.FullName, "session.dpapi");
        var originalSession = await File.ReadAllBytesAsync(sessionPath);
        await cache.SaveDevicesAsync(snapshot, default);
        CollectionAssert.AreEqual(originalSession, await File.ReadAllBytesAsync(sessionPath));
        var encrypted = await File.ReadAllBytesAsync(Path.Combine(_directory.FullName, "devices.dpapi"));
        Assert.AreEqual(-1, encrypted.AsSpan().IndexOf("phone-B"u8));
        Assert.AreEqual(-1, encrypted.AsSpan().IndexOf("test.chat"u8));
        var clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        using var document = JsonDocument.Parse(clear);
        Assert.AreEqual("123456", document.RootElement.GetProperty("Uid").GetString());

        var restored = new XiaomiAccountService(_directory.FullName,
            _ => throw new AssertFailedException("设备缓存只能在本地读写。"));
        Assert.IsNull(await restored.LoadDevicesAsync(default));
        Assert.IsTrue(await restored.RestoreAsync(default));
        var loaded = await restored.LoadDevicesAsync(default);
        Assert.IsNotNull(loaded);
        CollectionAssert.AreEqual(devices, loaded.Devices.ToArray());
        Assert.AreEqual(snapshot.SelectedId, loaded.SelectedId);

        await restored.SaveDevicesAsync(new([], null), default);
        var empty = await restored.LoadDevicesAsync(default);
        Assert.IsNotNull(empty);
        Assert.IsEmpty(empty.Devices);
        Assert.IsNull(empty.SelectedId);
        restored.SignOut();
        restored.SignOut();
        await restored.SaveDevicesAsync(snapshot, default);
        Assert.IsNull(await restored.LoadDevicesAsync(default));
        Assert.IsEmpty(_directory.GetFiles());
    }

    [TestMethod]
    public async Task DeviceCachePersistsAnAddressOnlyChangeAndForgetsTheHintWithTheDevice()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        var hint = new DeviceReconnectHint("192.168.1.20", 34567, "adapter-1", "192.168.1.10",
            24, "192.168.1.1", DateTimeOffset.UtcNow);
        var phone = new TransferDevice("connection", "手机")
        {
            StableId = new string('A', 64), ReconnectHint = hint
        };
        var catalog = new DeviceCatalog();
        catalog.Update([phone]);
        var original = catalog.Snapshot;
        await service.SaveDevicesAsync(original, default);

        var moved = hint with { Address = "192.168.1.21" };
        catalog.Update([phone with { ReconnectHint = moved }]);
        Assert.AreNotSame(original, catalog.Snapshot);
        Assert.AreEqual(hint, original.Devices.Single().ReconnectHint);
        await service.SaveDevicesAsync(catalog.Snapshot, default);

        var restored = new XiaomiAccountService(_directory.FullName,
            _ => throw new AssertFailedException("读取重连提示只能使用本地缓存。"));
        Assert.IsTrue(await restored.RestoreAsync(default));
        var loaded = await restored.LoadDevicesAsync(default);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(phone.StableId, loaded.SelectedId);
        Assert.AreEqual(moved, loaded.Devices.Single().ReconnectHint);

        var offline = new DeviceCatalog(loaded);
        Assert.IsTrue(offline.ForgetOffline(phone.StableId));
        await restored.SaveDevicesAsync(offline.Snapshot, default);
        var cleared = await restored.LoadDevicesAsync(default);
        Assert.IsNotNull(cleared);
        Assert.IsEmpty(cleared.Devices);
        Assert.IsNull(cleared.SelectedId);
    }

    [TestMethod]
    public async Task LegacyDeviceCacheKeepsClipboardAndDefaultsNotificationsToOff()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        var legacy = XiaomiSessionProtection.Protect(new
        {
            Uid = "123456",
            Devices = new[] { new { StableId = "phone", Name = "手机", ClipboardEnabled = true } },
            SelectedId = "phone"
        });
        await File.WriteAllBytesAsync(Path.Combine(_directory.FullName, "devices.dpapi"), legacy);
        var snapshot = await service.LoadDevicesAsync(default);
        Assert.IsNotNull(snapshot);
        Assert.AreEqual("phone", snapshot.SelectedId);
        var device = snapshot.Devices.Single();
        Assert.IsTrue(device.ClipboardEnabled);
        Assert.IsFalse(device.NotificationsEnabled);
        Assert.IsNull(device.NotificationPackages);
        Assert.IsNull(device.ReconnectHint);

        string[] apps = ["test.chat"];
        var enabled = device with { NotificationsEnabled = true, NotificationPackages = apps };
        apps[0] = "test.changed";
        await service.SaveDevicesAsync(new([enabled], device.StableId), default);
        var restored = await service.LoadDevicesAsync(default);
        Assert.IsNotNull(restored);
        Assert.AreEqual(new RememberedDevice("phone", "手机", true, true, ["test.chat"]), restored.Devices.Single());
    }

    [TestMethod]
    public async Task DeviceCacheRejectsAnotherXiaomiAccountUnderTheSameWindowsUser()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        await service.SaveDevicesAsync(new([new("first", "手机")], "first"), default);

        _server.UserId = 987654;
        await service.SignInAsync(DisplayAsync, default);
        Assert.IsNull(await service.LoadDevicesAsync(default));
        await service.SaveDevicesAsync(new([new("second", "平板")], "second"), default);
        var restored = CreateService();
        Assert.IsTrue(await restored.RestoreAsync(default));
        Assert.AreEqual("second", (await restored.LoadDevicesAsync(default))?.SelectedId);
    }

    [TestMethod]
    public async Task CorruptDeviceCacheDoesNotBlockRestoreOrReplacement()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        var path = Path.Combine(_directory.FullName, "devices.dpapi");
        static byte[] Protect(RememberedDevice?[]? devices, string? selectedId = null) =>
            XiaomiSessionProtection.Protect(new { Uid = "123456", Devices = devices, SelectedId = selectedId });

        var devices = Enumerable.Range(1, 20).Select(i => new RememberedDevice($"id-{i}", $"手机 {i}")).ToArray();
        byte[][] badFiles =
        [
            [],
            [1, 2, 3],
            XiaomiSessionProtection.Protect(new { Uid = "123456" }),
            Protect(null),
            Protect([null]),
            Protect([devices[0], devices[0]]),
            Protect([devices[0]], "missing"),
            Protect([devices[0] with { NotificationsEnabled = true }]),
            Protect([devices[0] with { NotificationsEnabled = true, NotificationPackages = [] }]),
            Protect([devices[0] with { NotificationPackages = ["test.chat", "test.chat"] }]),
            Protect([devices[0] with { NotificationPackages = ["test.chat", "bad/package"] }]),
            Protect([.. devices, new("extra", "平板")])
        ];
        foreach (var invalid in badFiles)
        {
            await File.WriteAllBytesAsync(path, invalid);
            Assert.IsTrue(await service.RestoreAsync(default));
            Assert.IsNull(await service.LoadDevicesAsync(default));
        }

        await service.SaveDevicesAsync(new(devices, null), default);
        var recovered = await service.LoadDevicesAsync(default);
        Assert.IsNotNull(recovered);
        CollectionAssert.AreEqual(devices, recovered.Devices.ToArray());
        using var account = await service.OpenAsync(false, default);
        Assert.AreEqual("123456", account.Uid);
    }

    [TestMethod]
    public async Task CancelledOrInvalidDeviceUpdatePreservesThePreviousSnapshot()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        await service.SaveDevicesAsync(new([new("phone", "手机")], "phone"), default);
        var replacement = new DeviceCacheSnapshot([new("tablet", "平板")], "tablet");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.LoadDevicesAsync(cancelled.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.SaveDevicesAsync(replacement, cancelled.Token));
        using var saving = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            DuringDeviceSaveAsync(service, saving.CancelAsync, saving.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SaveDevicesAsync(replacement with { SelectedId = "missing" }, default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SaveDevicesAsync(new([new("phone", "手机", NotificationsEnabled: true)], "phone"), default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SaveDevicesAsync(new([new("phone", "手机", NotificationPackages: ["bad"])], "phone"), default));
        Assert.AreEqual("phone", (await service.LoadDevicesAsync(default))?.SelectedId);
        Assert.IsEmpty(_directory.GetFiles("*.tmp"));
    }

    [TestMethod]
    public async Task FailedDeviceCacheReplacementPreservesTheFileAndAllowsRetry()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        await service.SaveDevicesAsync(new([new("phone", "手机")], "phone"), default);
        var path = Path.Combine(_directory.FullName, "devices.dpapi");
        var original = await File.ReadAllBytesAsync(path);
        var replacement = new DeviceCacheSnapshot([new("tablet", "平板")], "tablet");

        // Windows 上保留只共享读取的句柄，禁止替换目标文件。
        using (File.OpenRead(path))
        {
            try
            {
                await service.SaveDevicesAsync(replacement, default);
                Assert.Fail("目标文件被占用时，保存应报告失败。");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(path));
            }
        }
        Assert.IsEmpty(_directory.GetFiles("*.tmp"));
        await service.SaveDevicesAsync(replacement, default);
        Assert.AreEqual("tablet", (await service.LoadDevicesAsync(default))?.SelectedId);
    }

    [TestMethod]
    public async Task LateDeviceSaveCannotOverwriteANewerSaveOrSurviveSameAccountSignIn()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        var latest = new RememberedDevice("new", "新手机", NotificationsEnabled: true, NotificationPackages: ["test.chat"]);
        await DuringDeviceSaveAsync(service, () =>
            service.SaveDevicesAsync(new([latest], latest.StableId), default));
        var saved = await service.LoadDevicesAsync(default);
        Assert.IsNotNull(saved);
        Assert.AreEqual(latest.StableId, saved.SelectedId);
        Assert.AreEqual(latest, saved.Devices.Single());

        await DuringDeviceSaveAsync(service, async () =>
        {
            service.SignOut();
            await service.SignInAsync(DisplayAsync, default);
        });
        Assert.IsNull(await service.LoadDevicesAsync(default));
        Assert.IsFalse(File.Exists(Path.Combine(_directory.FullName, "devices.dpapi")));
        Assert.IsEmpty(_directory.GetFiles("*.tmp"));
    }

    // 在保存取得账号和写入序号之后暂停枚举，固定两次提交的先后顺序。
    private static async Task DuringDeviceSaveAsync(XiaomiAccountService service, Func<Task> action,
        CancellationToken cancellationToken = default)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var snapshot = new DeviceCacheSnapshot(new PausedDeviceList(started, resume), "old");
        var pending = Task.Run(() => service.SaveDevicesAsync(snapshot, cancellationToken));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await action();
        }
        finally
        {
            resume.Set();
            await pending;
        }
    }

    private sealed class PausedDeviceList(TaskCompletionSource started, ManualResetEventSlim resume)
        : IReadOnlyList<RememberedDevice>
    {
        public int Count => 1;
        public RememberedDevice this[int index]
        {
            get
            {
                started.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(10)))
                    throw new AssertFailedException("等待并发账号操作超时。");
                return new("old", "旧手机");
            }
        }

        public IEnumerator<RememberedDevice> GetEnumerator()
        {
            yield return this[0];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [TestMethod]
    public async Task CancellingWhenQrIsDisplayedStopsBeforePolling()
    {
        var service = CreateService();
        using var stop = new CancellationTokenSource();
        var login = service.SignInAsync(async image =>
        {
            await DisplayAsync(image);
            await stop.CancelAsync();
        }, stop.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => login);
        Assert.AreEqual(1, _displayCount);
        Assert.AreEqual(3, _server.Requests);
        Assert.IsEmpty(_directory.GetFileSystemInfos());
    }

    [TestMethod]
    public async Task ConcurrentConnectionsOwnTheirKeysAndCertificates()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        var connections = await Task.WhenAll(service.OpenAsync(false, default), service.OpenAsync(false, default));
        using var second = connections[1];
        connections[0].Dispose();
        using var publicKey = second.Cert3.GetECDsaPublicKey();
        Assert.IsNotNull(publicKey);
        var signature = second.Key.SignData("challenge"u8, HashAlgorithmName.SHA256);
        Assert.IsTrue(publicKey.VerifyData("challenge"u8, signature, HashAlgorithmName.SHA256));
    }

    [TestMethod]
    public async Task ReceiverFailureResumesOnlyOnExplicitSignInAndReusesAuthorization()
    {
        var service = CreateService();
        _server.BeforeReceive = _ => throw new HttpRequestException("offline-token");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.SignInAsync(DisplayAsync, default));
        Assert.DoesNotContain("offline-token", error.ToString());
        Assert.IsEmpty(_directory.GetFiles());
        int requests = _server.Requests;
        Assert.IsFalse(await service.RestoreAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.OpenAsync(true, default));
        Assert.AreEqual(requests, _server.Requests);

        _server.BeforeReceive = null;
        await service.SignInAsync(DisplayAsync, default);
        Assert.AreEqual(1, _displayCount);
        CollectionAssert.AreEqual(new[] { 4, 21, 21 }, _server.RegisteredTypes);
        Assert.IsTrue(await service.RestoreAsync(default));
    }

    [TestMethod]
    public async Task SignOutDiscardsPendingAuthorizationAfterReceiverTimeout()
    {
        var service = CreateService();
        _server.BeforeReceive = _ => throw new TaskCanceledException();
        await Assert.ThrowsAsync<TimeoutException>(() => service.SignInAsync(DisplayAsync, default));
        service.SignOut();
        _server.BeforeReceive = null;
        await service.SignInAsync(DisplayAsync, default);
        Assert.AreEqual(2, _displayCount);
        CollectionAssert.AreEqual(new[] { 4, 21, 4, 21 }, _server.RegisteredTypes);
    }

    [TestMethod]
    public async Task DifferentReceiverAccountCannotReplaceAnExistingSession()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        var path = _directory.GetFiles().Single().FullName;
        var original = await File.ReadAllBytesAsync(path);
        _server.ReceiverUid = "987654";
        await Assert.ThrowsAsync<InvalidDataException>(() => service.SignInAsync(DisplayAsync, default));
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(path));
        Assert.IsTrue(await service.RestoreAsync(default));
    }

    [TestMethod]
    public async Task CancellationDuringRegistrationPreservesTheCompletePreviousSession()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        var path = _directory.GetFiles().Single().FullName;
        var original = await File.ReadAllBytesAsync(path);
        using var cancelled = new CancellationTokenSource();
        _server.BeforeReceive = _ => cancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.SignInAsync(DisplayAsync, cancelled.Token));
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(path));
        Assert.AreEqual(1, _directory.GetFiles().Length);
        Assert.IsTrue(await service.RestoreAsync(default));
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.RestoreAsync(cancelled.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.OpenAsync(false, cancelled.Token));
    }

    [TestMethod]
    public async Task SignOutCancelsInFlightRegistrationAndPreventsLateCommit()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeReceive = token =>
        {
            started.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var login = service.SignInAsync(DisplayAsync, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SignInAsync(DisplayAsync, default));
        service.SignOut();
        await Assert.ThrowsAsync<OperationCanceledException>(() => login);
        Assert.IsEmpty(_directory.GetFiles());
        Assert.IsFalse(await service.RestoreAsync(default));
    }

    [TestMethod]
    public async Task RestoreRejectsMixedIdentitiesWrongKeysAndCorruptCiphertext()
    {
        var service = CreateService();
        await service.SignInAsync(DisplayAsync, default);
        var path = _directory.GetFiles().Single().FullName;
        var encrypted = await File.ReadAllBytesAsync(path);
        using var session = XiaomiSessionProtection.Unprotect<XiaomiSession>(encrypted);
        var wrongAccount = session with { Uid = "987654" };
        var wrongKey = session with { Receiver = session.Receiver with { PrivateKey = session.Sender.PrivateKey } };
        var wrongRole = session with { Receiver = session.Sender };
        foreach (var invalid in new[] { wrongAccount, wrongKey, wrongRole })
        {
            await File.WriteAllBytesAsync(path, XiaomiSessionProtection.Protect(invalid));
            Assert.IsFalse(await service.RestoreAsync(default));
        }
        encrypted[^1] ^= 1;
        await File.WriteAllBytesAsync(path, encrypted);
        Assert.IsFalse(await service.RestoreAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.OpenAsync(true, default));
    }

    [TestMethod]
    public void PeerCertificateMustMatchIssuerAccountDeviceTypeAndDiscovery()
    {
        using var account = _server.Authority.CreateAccount(_directory.FullName, receive: false);
        using var foreign = new TestXiaomiAuthority();
        using var correct = _server.Authority.Peer("123456");
        using var wrongAccount = _server.Authority.Peer("987654");
        using var wrongIssuer = foreign.Peer("123456");
        using var expired = _server.Authority.Peer("123456", expired: true);
        var shortId = XiaomiLyraAccount.ShortIdForCertificate(correct);
        Assert.AreSame(correct, account.ValidatePeerCertificate(correct, 1, shortId));
        Assert.Throws<InvalidDataException>(() => account.ValidatePeerCertificate(correct, 2));
        Assert.Throws<InvalidDataException>(() => account.ValidatePeerCertificate(correct, 1, "FFFFFFFF"));
        Assert.Throws<InvalidDataException>(() => account.ValidatePeerCertificate(wrongAccount, 1));
        Assert.Throws<InvalidDataException>(() => account.ValidatePeerCertificate(wrongIssuer, 1));
        Assert.Throws<InvalidDataException>(() => account.ValidatePeerCertificate(expired, 1));
    }

    public void Dispose()
    {
        _server.Dispose();
        _directory.Delete(recursive: true);
    }

    // 所有 HTTP 请求都在内存中处理。测试 CA 验证 CSR 后只为本次请求的公钥签发证书。
    internal sealed class OfflineXiaomi : IDisposable
    {
        private static readonly byte[] Security = "offline-security"u8.ToArray();
        private int _requests;
        internal TestXiaomiAuthority Authority { get; } = new();
        internal List<int> RegisteredTypes { get; } = [];
        internal Func<CancellationToken, Task>? BeforeReceive { get; set; }
        internal int UserId { get; set; } = 123456;
        internal string? ReceiverUid { get; set; }
        internal int Requests => Volatile.Read(ref _requests);

        internal HttpMessageHandler CreateHandler(CookieContainer? cookies) => new Handler(this, cookies);

        private sealed class Handler(OfflineXiaomi server, CookieContainer? cookies) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref server._requests);
                var uri = request.RequestUri!;
                switch (uri.AbsolutePath)
                {
                    case "/pass/serviceLogin":
                        return Json(new { sid = "miconnect", qs = "q", callback = "c", serviceParam = "p", _sign = "s" });
                    case "/longPolling/loginUrl":
                        return Json(new { code = 0, qr = "https://offline.invalid/qr", lp = "https://offline.invalid/poll", timeout = 60 });
                    case "/qr":
                        return new HttpResponseMessage { Content = new ByteArrayContent("offline-qr"u8.ToArray()) };
                    case "/poll":
                        return Json(new { code = 0, location = "https://offline.invalid/done", userId = server.UserId,
                            cUserId = "masked", ssecurity = Convert.ToBase64String(Security) });
                    case "/done":
                        cookies!.Add(uri, new Cookie("miconnect_serviceToken", "offline-token"));
                        return new HttpResponseMessage { RequestMessage = request };
                    case "/app/appgateway/miot/miconnect_server/MiconnectService/common/lv2Cert":
                        return Json(new { code = 0, result = new { cert = server.Authority.IssuerPem } }, prefix: false);
                    case "/app/appgateway/miot/miconnect_server/MiconnectService/common/lyra/getCert":
                        return await server.RegisterAsync(request, cancellationToken);
                    default:
                        throw new AssertFailedException("收到未预期的请求。");
                }
            }

            private static HttpResponseMessage Json(object value, bool prefix = true) =>
                new() { Content = new StringContent((prefix ? "&&&START&&&" : "") + JsonSerializer.Serialize(value)) };
        }

        private async Task<HttpResponseMessage> RegisterAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("serviceToken=offline-token; cUserId=masked", request.Headers.GetValues("Cookie").Single());
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
            var nonce = Convert.FromBase64String(form["_nonce"]!);
            var key = SHA256.HashData(Security.Concat(nonce).ToArray());
            var path = request.RequestUri!.AbsolutePath["/app".Length..];
            var input = $"POST&{path}&data={form["data"]}&rc4_hash__={form["rc4_hash__"]}&{Convert.ToBase64String(key)}";
            Assert.AreEqual(Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(input))), form["signature"]);
            var payload = XiaomiLyraCrypto.Decrypt(key, Convert.FromBase64String(form["data"]!));
            Assert.AreEqual((byte)'\n', payload[^1]);
            using var document = JsonDocument.Parse(payload);
            var type = document.RootElement.GetProperty("deviceType").GetInt32();
            lock (RegisteredTypes)
                RegisteredTypes.Add(type);
            if (type == 21 && BeforeReceive is not null)
                await BeforeReceive(cancellationToken);

            var csr = document.RootElement.GetProperty("csr").GetString()!;
            var signingRequest = CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256);
            if (type == 21 && ReceiverUid is not null)
            {
                var did = document.RootElement.GetProperty("did").GetString()!;
                var subject = new X500DistinguishedName("CN=" + XiaomiLyraAccount.DeviceSubject(ReceiverUid, did, type));
                signingRequest = new CertificateRequest(subject, signingRequest.PublicKey, HashAlgorithmName.SHA256);
            }
            using var certificate = Authority.Issue(signingRequest);
            var response = JsonSerializer.SerializeToUtf8Bytes(new { code = 0, result = new { cert = certificate.ExportCertificatePem() } });
            return new HttpResponseMessage
            {
                Content = new StringContent(Convert.ToBase64String(XiaomiLyraCrypto.Encrypt(key, response)))
            };
        }

        public void Dispose() => Authority.Dispose();
    }
}

/// <summary>每个测试创建一个临时签发者，收发两端共享该签发者，独立持有各自的设备密钥。</summary>
internal sealed class TestXiaomiAuthority : IDisposable
{
    private readonly X509Certificate2 _issuer;

    internal TestXiaomiAuthority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Offline Xiaomi", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        _issuer = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(3));
    }

    internal string IssuerPem => _issuer.ExportCertificatePem();

    internal XiaomiLyraAccount CreateAccount(string directory, bool receive, string uid = "123456")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = "offline-" + Guid.NewGuid().ToString("N");
        var name = XiaomiLyraAccount.DeviceSubject(uid, XiaomiLyraAccount.DeviceHash(id),
            XiaomiLyraAccount.DeviceTypeFor(receive));
        using var certificate = Issue(new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256));
        using var identity = new XiaomiDeviceIdentity(id, key.ExportPkcs8PrivateKey(), certificate.ExportCertificatePem());
        return XiaomiLyraAccount.Open(directory, uid, IssuerPem, identity, receive);
    }

    internal X509Certificate2 Peer(string uid, bool expired = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = XiaomiLyraAccount.DeviceSubject(uid, XiaomiLyraAccount.DeviceHash("phone"), 1);
        return Issue(new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256), expired);
    }

    internal X509Certificate2 Issue(CertificateRequest request, bool expired = false) =>
        request.Create(_issuer, DateTimeOffset.UtcNow.AddDays(-2),
            DateTimeOffset.UtcNow.AddDays(expired ? -1 : 1), RandomNumberGenerator.GetBytes(12));

    public void Dispose() => _issuer.Dispose();
}
