using System.Text.Json;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class DeviceCatalogTests
{
    private static readonly DeviceReconnectHint Hint = new("192.168.1.20", 34567, "adapter-1",
        "192.168.1.10", 24, "192.168.1.1", DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));

    [TestMethod]
    public void FutureCacheTimestampCannotPreventAValidEndpointUpdate()
    {
        var cached = new RememberedDevice("phone", "手机")
        {
            ReconnectHint = Hint with { Port = 1111, VerifiedAt = DateTimeOffset.MaxValue }
        };
        var catalog = new DeviceCatalog(new([cached], "phone"));
        catalog.Update([new TransferDevice("phone", "手机") { ReconnectHint = Hint }]);
        Assert.AreEqual(Hint, catalog.Selected?.ReconnectHint);
    }

    [TestMethod]
    public void ChangingReconnectHintPreservesTransferDeviceIdentityAndConnection()
    {
        var device = new TransferDevice("connection", "手机")
        {
            StableId = "phone", ConnectionGeneration = Guid.NewGuid(), ReconnectHint = Hint
        };
        var updated = device with { ReconnectHint = Hint with { Address = "192.168.1.21" } };

        Assert.AreEqual(device, updated);
        Assert.AreEqual(device.GetHashCode(), updated.GetHashCode());
        Assert.IsTrue(device.IsSameConnection(updated));
    }

    [TestMethod]
    public void CatalogKeepsLatestAuthenticatedHintPerStableIdUntilForgotten()
    {
        var first = new TransferDevice("first", "手机") { StableId = "phone-A", ReconnectHint = Hint };
        var latest = Hint with { Port = 45678, VerifiedAt = Hint.VerifiedAt.AddMinutes(1) };
        var second = first with { Id = "second", ReconnectHint = latest };
        var other = new TransferDevice("other", first.Name) { StableId = "phone-a" };
        var catalog = new DeviceCatalog();
        catalog.Update([first, second, other], first.StableId);
        catalog.SetPreferredRecipient(first.StableId, true);
        var saved = catalog.Snapshot;
        Assert.HasCount(2, saved.Devices);
        Assert.AreEqual(latest, catalog.Selected?.ReconnectHint);
        Assert.IsNull(saved.Devices.Single(item => item.StableId == other.StableId).ReconnectHint);

        catalog.Update([first, other]);
        catalog.Update([first with { ReconnectHint = null }, other]);
        Assert.AreSame(saved, catalog.Snapshot);
        Assert.IsFalse(catalog.ForgetOffline(first.StableId));

        catalog.Update([]);
        var restored = new DeviceCatalog(catalog.Snapshot);
        Assert.AreEqual(latest, restored.Selected?.ReconnectHint);
        Assert.IsTrue(restored.ForgetOffline(first.StableId));
        Assert.AreEqual(other.StableId, restored.Snapshot.Devices.Single().StableId);
        restored.Update([first with { ReconnectHint = null }], first.StableId);
        Assert.AreEqual(new RememberedDevice(first.StableId, first.Name), restored.Selected);
    }

    [TestMethod]
    public void NotificationSelectionFollowsOnlyTheAuthenticatedStableIdAndSurvivesDisabling()
    {
        var first = new TransferDevice("address-1", "手机") { StableId = "phone-A" };
        var second = new TransferDevice("address-2", "手机") { StableId = "phone-a" };
        var catalog = new DeviceCatalog();
        catalog.Update([first, second], first.StableId);
        var original = catalog.Snapshot;
        string[] apps = ["test.chat", "test.mail"];
        catalog.SetNotifications(second.StableId, true, apps);
        apps[0] = "test.changed";
        catalog.SetClipboardEnabled(second.StableId, true);
        var enabled = catalog.Snapshot;
        var expected = new RememberedDevice(second.StableId, second.Name, true, true, ["test.chat", "test.mail"]);
        Assert.AreEqual(expected, enabled.Devices[1]);
        Assert.AreEqual(first.StableId, enabled.SelectedId);
        Assert.IsFalse(original.Devices.Any(item => item.NotificationsEnabled));
        Assert.AreEqual(new RememberedDevice(first.StableId, first.Name), catalog.Selected);
        catalog.SetNotifications("unknown", true, ["test.chat"]);
        catalog.SetNotifications(second.StableId, true, ["test.chat", "test.mail"]);
        catalog.Update([first, second]);
        Assert.AreSame(enabled, catalog.Snapshot);

        catalog.Update([]);
        var restored = new DeviceCatalog(catalog.Snapshot);
        var renamed = second with { Id = "address-3", Name = "我的手机" };
        restored.Update([renamed, first], second.StableId);
        Assert.AreEqual(expected with { Name = renamed.Name }, restored.Selected);
        restored.Update([first]);
        restored.SetNotifications(second.StableId, false, []);
        var disabled = expected with { Name = renamed.Name, NotificationsEnabled = false };
        Assert.AreEqual(disabled, restored.Selected);
        Assert.AreEqual(disabled, new DeviceCatalog(restored.Snapshot).Selected);
        restored.Update([first, renamed]);
        restored.SetNotifications(second.StableId, false, ["test.other"]);
        Assert.AreEqual(disabled with { NotificationPackages = ["test.other"] }, restored.Selected);
        Assert.AreEqual(expected, enabled.Devices[1]);
    }

    [TestMethod]
    public void ConcurrentRenameAndPreferenceChangesMergeOnTheSameDevice()
    {
        var catalog = new DeviceCatalog();
        catalog.Update([new("phone", "手机")]);
        Parallel.Invoke(
            () => catalog.SetNotifications("phone", true, ["test.chat"]),
            () => catalog.SetClipboardEnabled("phone", true),
            () => catalog.Update([new("phone", "重命名后")]));

        var expected = new RememberedDevice("phone", "重命名后", true, true, ["test.chat"]);
        Assert.AreEqual(expected, catalog.Selected);
        Assert.AreEqual(expected, catalog.Choices.Single());
        Assert.AreEqual(expected, catalog.Snapshot.Devices.Single());
    }

    [TestMethod]
    public void InvalidOrOversizeAppSelectionsCannotEnableOrReplaceNotifications()
    {
        var catalog = new DeviceCatalog();
        catalog.Update([new("phone", "手机")]);
        var original = catalog.Snapshot;
        var longest = "a." + new string('b', NotificationApps.MaximumLength - 2);
        var apps = Enumerable.Range(0, NotificationApps.MaximumCount).Select(i => $"test.app_{i}").ToArray();
        apps[0] = longest;
        string[][] invalid =
        [
            [], [null!], [""], ["test"], ["test."], ["test..chat"], ["test.1chat"], ["test.chat "],
            ["test.chat", "test.chat"], [longest + "x"], [.. apps, "test.extra"]
        ];
        foreach (var selection in invalid)
            catalog.SetNotifications("phone", true, selection);
        Assert.AreSame(original, catalog.Snapshot);
        catalog.SetNotifications("phone", true, apps);
        var enabled = catalog.Snapshot;
        Assert.AreEqual(NotificationApps.MaximumCount, catalog.Selected?.NotificationPackages?.Count);
        foreach (var selection in invalid)
            catalog.SetNotifications("phone", true, selection);
        Assert.AreSame(enabled, catalog.Snapshot);
    }

    [TestMethod]
    public void FullCacheKeepsBothSyncPreferencesAndTheSelectedDevice()
    {
        var devices = Enumerable.Range(1, DeviceCacheSnapshot.MaxDevices + 2)
            .Select(i => new TransferDevice($"id-{i}", $"手机 {i}")).ToArray();
        var catalog = new DeviceCatalog();
        catalog.Update(devices, devices[0].StableId);
        catalog.SetClipboardEnabled(devices[^2].StableId, true);
        catalog.SetNotifications(devices[^1].StableId, true, ["test.chat"]);
        var saved = catalog.Snapshot;
        catalog.Update(devices);
        Assert.AreSame(saved, catalog.Snapshot);
        Assert.AreEqual(devices.Length, catalog.Choices.Count);
        Assert.AreEqual(DeviceCacheSnapshot.MaxDevices, saved.Devices.Count);
        Assert.AreEqual(devices[0].StableId, saved.SelectedId);
        Assert.AreEqual(devices[^2].StableId, saved.Devices.Single(item => item.ClipboardEnabled).StableId);
        Assert.AreEqual(devices[^1].StableId, saved.Devices.Single(item => item.NotificationsEnabled).StableId);
    }

    [TestMethod]
    public void ClipboardPreferenceFollowsStableIdAcrossDisconnectRenameAndAddressChange()
    {
        var first = new TransferDevice("address-1", "手机") { StableId = "phone-A" };
        var second = new TransferDevice("address-2", "手机") { StableId = "phone-a" };
        var catalog = new DeviceCatalog();
        catalog.Update([first, new("tablet", "平板"), second], first.StableId);
        var original = catalog.Snapshot;

        catalog.SetClipboardEnabled(second.StableId, true);

        var enabled = new RememberedDevice(second.StableId, second.Name, true);
        Assert.AreEqual(new RememberedDevice(first.StableId, first.Name), catalog.Selected);
        Assert.AreEqual(first.StableId, catalog.Snapshot.SelectedId);
        Assert.Contains(enabled, catalog.Choices);
        Assert.AreEqual(enabled, catalog.Snapshot.Devices[2]);
        Assert.IsFalse(original.Devices.Any(device => device.ClipboardEnabled));

        catalog.Update([]);
        var restored = new DeviceCatalog(catalog.Snapshot);
        Assert.Contains(enabled, restored.Choices);
        var renamed = second with { Id = "address-3", Name = "我的手机" };
        restored.Update([renamed, first], second.StableId);
        Assert.AreEqual(enabled with { Name = renamed.Name }, restored.Selected);
        Assert.Contains(new RememberedDevice(first.StableId, first.Name), restored.Choices);

        restored.Update([first]);
        restored.SetClipboardEnabled(second.StableId, false);
        var disabled = new RememberedDevice(second.StableId, renamed.Name);
        Assert.AreEqual(disabled, restored.Selected);
        Assert.Contains(disabled, restored.Choices);
        Assert.AreEqual(disabled, new DeviceCatalog(restored.Snapshot).Selected);
        restored.Update([first, renamed]);
        Assert.AreEqual(disabled, restored.Selected);
    }

    [TestMethod]
    public void UnknownAndUnchangedClipboardPreferencesReuseSnapshot()
    {
        var catalog = new DeviceCatalog();
        catalog.Update([new("phone", "手机")]);
        var original = catalog.Snapshot;
        catalog.SetClipboardEnabled("unknown", true);
        catalog.SetClipboardEnabled("phone", false);
        Assert.AreSame(original, catalog.Snapshot);
        Assert.HasCount(1, catalog.Choices);

        catalog.SetClipboardEnabled("phone", true);
        var enabled = catalog.Snapshot;
        Assert.AreEqual(new RememberedDevice("phone", "手机", true), catalog.Selected);
        Assert.AreEqual(catalog.Selected, catalog.Choices.Single());
        Assert.AreEqual(catalog.Selected, enabled.Devices.Single());
        catalog.SetClipboardEnabled("phone", true);
        catalog.Update([new("phone", "手机")]);
        Assert.AreSame(enabled, catalog.Snapshot);
    }

    [TestMethod]
    public void LegacyCacheDefaultsClipboardToOffAndNewPreferenceRoundTrips()
    {
        const string legacy = """
            {"Devices":[{"StableId":"phone","Name":"手机"}],"SelectedId":"phone"}
            """;
        var options = new JsonSerializerOptions
        {
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true
        };
        var catalog = new DeviceCatalog(JsonSerializer.Deserialize<DeviceCacheSnapshot>(legacy, options));
        Assert.AreEqual(new RememberedDevice("phone", "手机", false), catalog.Selected);

        catalog.SetClipboardEnabled("phone", true);
        var json = JsonSerializer.Serialize(catalog.Snapshot, options);
        var restored = new DeviceCatalog(JsonSerializer.Deserialize<DeviceCacheSnapshot>(json, options));
        Assert.AreEqual(new RememberedDevice("phone", "手机", true), restored.Selected);
    }

    [TestMethod]
    public void ClipboardPreferenceBeyondCacheLimitPreservesSelectionAndOnlineChoices()
    {
        var devices = Enumerable.Range(1, DeviceCacheSnapshot.MaxDevices + 1)
            .Select(i => new TransferDevice($"id-{i}", $"手机 {i}")).ToArray();
        var catalog = new DeviceCatalog();
        catalog.Update(devices, devices[0].StableId);
        var last = devices[^1];
        Assert.IsFalse(catalog.Snapshot.Devices.Any(device => device.StableId == last.StableId));

        catalog.SetClipboardEnabled(last.StableId, true);
        var saved = catalog.Snapshot;
        Assert.AreEqual(DeviceCacheSnapshot.MaxDevices, saved.Devices.Count);
        Assert.AreEqual(devices[0].StableId, saved.SelectedId);
        Assert.Contains(new RememberedDevice(last.StableId, last.Name, true), saved.Devices);
        catalog.Update(devices);
        Assert.AreSame(saved, catalog.Snapshot);

        foreach (var device in devices)
            catalog.SetClipboardEnabled(device.StableId, true);
        catalog.Update(devices);
        Assert.AreEqual(devices.Length, catalog.Choices.Count);
        Assert.IsTrue(catalog.Choices.All(device => device.ClipboardEnabled));
        Assert.AreEqual(DeviceCacheSnapshot.MaxDevices, catalog.Snapshot.Devices.Count);
        Assert.AreEqual(devices[0].StableId, new DeviceCatalog(catalog.Snapshot).Selected?.StableId);
    }

    [TestMethod]
    public void SelectionSurvivesRestartPartialDiscoveryAndAddressChange()
    {
        var first = new TransferDevice("address-1/a", "手机") { StableId = "a" };
        var second = new TransferDevice("address-2/b", "手机") { StableId = "b" };
        var catalog = new DeviceCatalog();
        catalog.Update([first, second], second.StableId);

        var restored = new DeviceCatalog(catalog.Snapshot);
        Assert.AreEqual(new RememberedDevice("b", "手机"), restored.Selected);
        restored.Update([first]);
        Assert.AreEqual("b", restored.Selected?.StableId);
        restored.Update([]);
        Assert.AreEqual(2, restored.Choices.Count);

        var renamed = second with { Id = "address-3/b", Name = "我的手机" };
        restored.Update([first, renamed]);
        Assert.AreEqual(new RememberedDevice("b", "我的手机"), restored.Selected);
        Assert.AreEqual(2, restored.Choices.Count);
        var saved = restored.Snapshot;
        restored.Update([first, renamed]);
        Assert.AreSame(saved, restored.Snapshot);
    }

    [TestMethod]
    public void FullCacheRemovesEvictedOfflineDeviceFromChoicesImmediately()
    {
        var cached = Enumerable.Range(1, DeviceCacheSnapshot.MaxDevices)
            .Select(i => new RememberedDevice($"id-{i}", $"手机 {i}")).ToArray();
        cached[2] = cached[2] with { ClipboardEnabled = true };
        cached[^1] = cached[^1] with { ReconnectHint = Hint };
        var catalog = new DeviceCatalog(new(cached, cached[0].StableId));
        var online = new TransferDevice("new", "新手机");

        catalog.Update([online]);

        Assert.AreEqual(cached[0], catalog.Selected);
        Assert.DoesNotContain(cached[^1], catalog.Choices);
        Assert.IsFalse(catalog.Snapshot.Devices.Any(item => item.StableId == cached[^1].StableId));
        Assert.Contains(new RememberedDevice(online.StableId, online.Name), catalog.Choices);
        var saved = catalog.Snapshot;
        catalog.Update([online]);
        Assert.AreSame(saved, catalog.Snapshot);
        var restored = new DeviceCatalog(catalog.Snapshot);
        CollectionAssert.AreEqual(restored.Choices.ToArray(), catalog.Choices.ToArray());
    }

    [TestMethod]
    public void DeviceLimitOnlyAffectsStorageAndAlwaysKeepsTheSelection()
    {
        var devices = Enumerable.Range(1, DeviceCacheSnapshot.MaxDevices + 1)
            .Select(i => new TransferDevice($"id-{i}", $"手机 {i}")).ToArray();
        var catalog = new DeviceCatalog();
        catalog.Update(devices, devices[^1].StableId);
        Assert.AreEqual(devices.Length, catalog.Choices.Count);
        Assert.AreEqual("手机 2", catalog.Choices[1].Name);
        Assert.AreEqual(DeviceCacheSnapshot.MaxDevices, catalog.Snapshot.Devices.Count);
        Assert.AreEqual(devices[^1].StableId, new DeviceCatalog(catalog.Snapshot).Selected?.StableId);
    }
}
