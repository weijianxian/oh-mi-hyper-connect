using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class DeviceCatalogTests
{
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
        var catalog = new DeviceCatalog(new(cached, cached[0].StableId));
        var online = new TransferDevice("new", "新手机");

        catalog.Update([online]);

        Assert.AreEqual(cached[0], catalog.Selected);
        Assert.DoesNotContain(cached[^1], catalog.Choices);
        Assert.Contains(new RememberedDevice(online.StableId, online.Name), catalog.Choices);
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
