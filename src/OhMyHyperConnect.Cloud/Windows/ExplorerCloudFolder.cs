using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Win32;
using OhMyHyperConnect.Core.Cloud;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;

namespace OhMyHyperConnect.Cloud;

// Windows 负责文件夹视图、逐项可用性图标和导航项。同步根的 Context 与 CFAPI 回调使用同一份身份。
// https://learn.microsoft.com/windows/win32/cfapi/build-a-cloud-file-sync-engine
internal sealed partial class ExplorerCloudFolder(string path, byte[] identity, string userSid)
{
    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string Classes = @"Software\Classes\CLSID\";
    private const string Desktop = Explorer + @"\Desktop\NameSpace\";
    private const string Title = "小米云盘";
    private const int NotFound = unchecked((int)0x80070490);
    private static readonly Guid Provider = new("10b96438-f1d9-48c3-b9bc-12c8633723c5");
    private static readonly string Icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico") + ",0";

    internal string Id { get; } = $"OhMyHyperConnect!{userSid}!{Convert.ToHexString(identity.AsSpan(0, 16))}";

    private StorageProviderSyncRootInfo? Find()
    {
        StorageProviderSyncRootInfo? info;
        try
        {
            info = StorageProviderSyncRootManager.GetSyncRootInformationForId(Id);
        }
        catch (COMException error) when (error.HResult == NotFound)
        {
            return null;
        }
        if (info == null) return null;
        if (!Matches(info.Id, info.Path?.Path, info.Context?.ToArray()))
            throw new CloudFolderException("云盘注册与当前账号或文件夹不匹配，请选择其他文件夹。");
        return info;
    }

    internal bool Matches(string? id, string? target, byte[]? context) =>
        string.Equals(id, Id, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(target, path, StringComparison.OrdinalIgnoreCase) &&
        context != null && context.AsSpan().SequenceEqual(identity);

    internal async Task<string> EnsureAsync(bool registered, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!StorageProviderSyncRootManager.IsSupported())
            throw new CloudFolderException("此系统未启用 Windows 云文件服务，请启用后重试。");

        var current = Find();
        if (!registered && current != null)
            throw new CloudFolderException("系统仍保留先前的云盘入口，请先断开该目录后再试。");

        // 旧版只有 CFAPI 注册。先由调用方核验整棵树，再就地补齐 Shell 注册，绝不先注销旧根。
        var shellPath = current == null ? null : ShellPath();
        if (current == null || current.DisplayNameResource != Title ||
            !string.Equals(current.IconResource, Icon, StringComparison.OrdinalIgnoreCase) || shellPath == null)
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(path).AsTask(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try
            {
                StorageProviderSyncRootManager.Register(new StorageProviderSyncRootInfo
                {
                    Id = Id,
                    Path = folder,
                    ProviderId = Provider,
                    DisplayNameResource = Title,
                    IconResource = Icon,
                    Version = typeof(ExplorerCloudFolder).Assembly.GetName().Version!.ToString(),
                    Context = CryptographicBuffer.CreateFromByteArray(identity),
                    HydrationPolicy = StorageProviderHydrationPolicy.Full,
                    PopulationPolicy = StorageProviderPopulationPolicy.AlwaysFull,
                    InSyncPolicy = StorageProviderInSyncPolicy.FileLastWriteTime,
                    HardlinkPolicy = StorageProviderHardlinkPolicy.None,
                    AllowPinning = false,
                    ShowSiblingsAsGroup = false
                });
            }
            catch (Exception error) when (error is COMException or UnauthorizedAccessException or ArgumentException)
            {
                throw new CloudFolderException("无法注册云盘。请选择有写入权限、位于其他同步目录之外的本地 NTFS 文件夹。");
            }
            if (Find() == null) throw new CloudFolderException("Windows 未能识别此云盘目录，请重新连接。");
            shellPath = ShellPath(repair: true) ?? throw new CloudFolderException("未能恢复小米云盘导航入口，请重新连接。");
        }
        RemoveLegacyEntry(Registry.CurrentUser);
        return shellPath;
    }

    // 仅用管理器生成的 CLSID 定位已有入口。通过命名空间打开时，核对目标仍是刚验证过的同步根。
    private string? ShellPath(bool repair = false)
    {
        using var root = Registry.LocalMachine.OpenSubKey(Explorer + @"\SyncRootManager\" + Id);
        if (!Guid.TryParse(root?.GetValue("NamespaceCLSID") as string, out var guid) || guid == Guid.Empty)
            return null;
        return ShellPath(Registry.CurrentUser, guid, repair);
    }

    internal string? ShellPath(RegistryKey user, Guid guid, bool repair)
    {
        const string pin = "System.IsPinnedToNameSpaceTree";
        var clsid = guid.ToString("B");
        using var folder = user.OpenSubKey(Classes + clsid);
        using var desktop = user.OpenSubKey(Desktop + clsid);
        using var bag = folder?.OpenSubKey(@"Instance\InitPropertyBag");
        var target = bag?.GetValue("TargetFolderPath", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (desktop?.GetValue(null) is { } owner && !string.Equals(owner as string, Id, StringComparison.OrdinalIgnoreCase) ||
            target != null && !string.Equals(target as string, path, StringComparison.OrdinalIgnoreCase))
            throw new CloudFolderException("小米云盘导航入口指向其他目录，请重新连接。");
        if (target == null || folder == null) return null;
        var pinned = folder.GetValue(pin) is 1;
        if (desktop != null && pinned) return "shell:::" + clsid;
        if (!repair) return null;

        // Windows 重新注册已有同步根时会保留旧的固定状态。只修复已核对目标的系统节点。
        if (desktop == null)
        {
            using var entry = user.CreateSubKey(Desktop + clsid);
            entry.SetValue(null, Id);
        }
        if (!pinned)
        {
            using var entry = user.OpenSubKey(Classes + clsid, writable: true);
            if (entry == null) return null;
            entry.SetValue(pin, 1);
        }
        if (user == Registry.CurrentUser) SHChangeNotify(0x08000000, 0, 0, 0);
        return "shell:::" + clsid;
    }

    internal void Unregister(bool registered)
    {
        if (Find() != null)
        {
            StorageProviderSyncRootManager.Unregister(Id);
        }
        else if (registered && CloudFilesNative.CfUnregisterSyncRoot(path) < 0)
        {
            throw new CloudFolderException("无法注销云盘目录，请关闭正在使用云盘文件的程序后重试。");
        }
        RemoveLegacyEntry(Registry.CurrentUser);
    }

    // 只清理由旧版自己写入的节点，不能删除相同短标识下的第三方入口。
    internal void RemoveLegacyEntry(RegistryKey user)
    {
        const string owner = "OhMyHyperConnect.Cloud";
        const string hidden = Explorer + @"\HideDesktopIcons\NewStartPanel";
        var clsid = new Guid(identity.AsSpan(0, 16)).ToString("B");
        var ownership = Convert.ToHexString(identity);
        using var folder = user.OpenSubKey(Classes + clsid);
        using var desktop = user.OpenSubKey(Desktop + clsid);
        if (folder == null && desktop == null) return;
        using var bag = folder?.OpenSubKey(@"Instance\InitPropertyBag");
        var target = bag?.GetValue("TargetFolderPath", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (folder != null && !Equals(folder.GetValue(owner), ownership) ||
            desktop != null && !Equals(desktop.GetValue(owner), ownership) ||
            target != null && !string.Equals(target as string, path, StringComparison.OrdinalIgnoreCase)) return;

        user.DeleteSubKey(Desktop + clsid, false);
        using (var icons = user.OpenSubKey(hidden, writable: true))
            icons?.DeleteValue(clsid, false);
        using (var key = user.OpenSubKey(Classes + clsid, writable: true))
        {
            key?.DeleteSubKey(@"Instance\InitPropertyBag", false);
            key?.DeleteSubKey("Instance", false);
            key?.DeleteSubKey("ShellFolder", false);
            key?.DeleteSubKey("DefaultIcon", false);
            key?.DeleteSubKey("InProcServer32", false);
        }
        user.DeleteSubKey(Classes + clsid, false);
        if (user == Registry.CurrentUser) SHChangeNotify(0x08000000, 0, 0, 0);
    }

    [LibraryImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
