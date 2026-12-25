using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.Cloud;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class ExplorerCloudFolderTests
{
    private const string Target = @"X:\本地 %TEMP%\小米云盘-测试";
    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string Hidden = Explorer + @"\HideDesktopIcons\NewStartPanel";
    private static readonly byte[] Identity = CloudFilesSnapshot.RootIdentity(Target, "demo", "test-user");
    private static readonly string Id = new Guid(Identity.AsSpan(0, 16)).ToString("B");
    private static readonly string ClassKey = @"Software\Classes\CLSID\" + Id;
    private static readonly string NamespaceKey = Explorer + @"\Desktop\NameSpace\" + Id;
    private readonly DirectoryInfo _sandbox = Directory.CreateTempSubdirectory("OHMC-Explorer-");

    // 每个用例只操作进程私有的临时配置单元，系统导航窗格不会看到测试项。
    private RegistryKey OpenHive()
    {
        const uint processAppKey = 1;
        var result = RegLoadAppKeyW(Path.Join(_sandbox.FullName, "user.hiv"), out var handle,
            RegistryRights.ReadKey | RegistryRights.WriteKey, processAppKey, 0);
        if (result != 0) throw new Win32Exception(result);
        return RegistryKey.FromHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegLoadAppKeyW(string path, out SafeRegistryHandle handle, RegistryRights rights,
        uint options, uint reserved);

    [TestCleanup]
    public void Cleanup() => _sandbox.Delete(recursive: true);

    private static readonly ExplorerCloudFolder Node = new(Target, Identity, "S-1-5-21-42");

    [TestMethod]
    public void SyncRootUsesUserAndAccountIdentityAndValidatesFullContext()
    {
        Assert.AreEqual("OhMyHyperConnect!S-1-5-21-42!" + Convert.ToHexString(Identity, 0, 16), Node.Id);
        Assert.IsTrue(Node.Matches(Node.Id, Target.ToUpperInvariant(), Identity));
        Assert.IsFalse(Node.Matches(Node.Id, Target, null));
        Assert.IsFalse(Node.Matches(Node.Id, Target + "2", Identity));
        Assert.IsFalse(Node.Matches(Node.Id + "2", Target, Identity));
        byte[] different = [.. Identity];
        different[^1] ^= 1;
        Assert.IsFalse(Node.Matches(Node.Id, Target, different));
        Assert.AreNotEqual(Node.Id, new ExplorerCloudFolder(Target, Identity, "S-1-5-21-43").Id);
    }

    private static void SeedLegacyEntry(RegistryKey user)
    {
        const string owner = "OhMyHyperConnect.Cloud";
        using var folder = user.CreateSubKey(ClassKey);
        using var desktop = user.CreateSubKey(NamespaceKey);
        using var properties = folder.CreateSubKey(@"Instance\InitPropertyBag");
        using var hidden = user.CreateSubKey(Hidden);
        folder.SetValue(owner, Convert.ToHexString(Identity));
        desktop.SetValue(owner, Convert.ToHexString(Identity));
        properties.SetValue("TargetFolderPath", Target, RegistryValueKind.ExpandString);
        folder.CreateSubKey("DefaultIcon").Dispose();
        folder.CreateSubKey("InProcServer32").Dispose();
        folder.CreateSubKey("ShellFolder").Dispose();
        hidden.SetValue(Id, 1);
        hidden.SetValue("another", 1);
    }

    [TestMethod]
    public void RepairRestoresPinAndMissingNamespaceOnlyForTheManagersTarget()
    {
        using var user = OpenHive();
        var guid = Guid.NewGuid();
        var clsid = guid.ToString("B");
        var key = @"Software\Classes\CLSID\" + clsid;
        var node = Explorer + @"\Desktop\NameSpace\" + clsid;
        const string pin = "System.IsPinnedToNameSpaceTree";
        Assert.IsNull(Node.ShellPath(user, guid, repair: true));
        Assert.IsNull(user.OpenSubKey(node));
        using var folder = user.CreateSubKey(key);
        using var bag = folder.CreateSubKey(@"Instance\InitPropertyBag");
        bag.SetValue("TargetFolderPath", Target, RegistryValueKind.ExpandString);
        folder.SetValue(pin, 0);
        Assert.IsNull(Node.ShellPath(user, guid, repair: false));
        Assert.AreEqual("shell:::" + clsid, Node.ShellPath(user, guid, repair: true));
        Assert.AreEqual(1, folder.GetValue(pin));
        using var entry = user.OpenSubKey(node, writable: true)!;
        Assert.AreEqual(Node.Id, entry.GetValue(null));
        Assert.AreEqual("shell:::" + clsid, Node.ShellPath(user, guid, repair: false));

        folder.SetValue(pin, 0);
        entry.SetValue(null, "different");
        Assert.Throws<CloudFolderException>(() => Node.ShellPath(user, guid, repair: true));
        Assert.AreEqual(0, folder.GetValue(pin));
        Assert.AreEqual("different", entry.GetValue(null));
        entry.SetValue(null, Node.Id);
        bag.SetValue("TargetFolderPath", Target + "2");
        Assert.Throws<CloudFolderException>(() => Node.ShellPath(user, guid, repair: true));
        Assert.AreEqual(0, folder.GetValue(pin));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("desktop")]
    [DataRow("class")]
    public void UpgradeRemovesOnlyOwnedLegacyNodeAndCanResume(string? missing)
    {
        using var user = OpenHive();
        SeedLegacyEntry(user);
        if (missing != null) user.DeleteSubKeyTree(missing == "class" ? ClassKey : NamespaceKey);
        Node.RemoveLegacyEntry(user);
        Node.RemoveLegacyEntry(user);
        Assert.IsNull(user.OpenSubKey(ClassKey));
        Assert.IsNull(user.OpenSubKey(NamespaceKey));
        using var icons = user.OpenSubKey(Hidden)!;
        Assert.IsNull(icons.GetValue(Id));
        Assert.AreEqual(1, icons.GetValue("another"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void LeavesForeignOwnersAndRedirectedTargetsAlone(bool foreignOwner)
    {
        using var user = OpenHive();
        SeedLegacyEntry(user);
        var path = foreignOwner ? NamespaceKey : ClassKey + @"\Instance\InitPropertyBag";
        var name = foreignOwner ? "OhMyHyperConnect.Cloud" : "TargetFolderPath";
        using (var key = user.OpenSubKey(path, writable: true)!)
            key.SetValue(name, "other");
        Node.RemoveLegacyEntry(user);
        using var retained = user.OpenSubKey(path)!;
        Assert.AreEqual("other", retained.GetValue(name));
    }
}
