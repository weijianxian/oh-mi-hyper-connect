using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Shell;

internal enum ExplorerMenuAction { Refresh, Enable, Disable, Migrate, Uninstall, Restore }

/// <summary>只管理当前用户完整的菜单注册。升级按旧路径迁移，卸载回滚按本次删除凭据恢复。</summary>
internal static class ExplorerMenu
{
    internal const string Caption = "用 Oh My Hyper Connect 发送";
    private const string VerbKey = @"Software\Classes\*\shell\OhMyHyperConnect.SendTo";
    private const string CommandKey = VerbKey + @"\command";
    private const string Owner = "OhMyHyperConnect.Executable.v1";
    private const string UndoKey = @"Software\OhMyHyperConnect.MenuUndo";
    private const string RemoveArgument = "--unregister-explorer-menu";
    private const string RefreshArgument = "--refresh-explorer-menu";
    private const string RestoreArgument = "--restore-explorer-menu";
    private const string MigrateArgument = "--migrate-shell-entries";

    // 仅由进程入口处理独立的维护命令，不能从重定向或 --send-to 后的路径触发。
    internal static bool TryHandleMaintenance(string[] args)
    {
        if (args is not [RemoveArgument or RefreshArgument or RestoreArgument or MigrateArgument, ..]) return false;
        try
        {
            switch (args)
            {
                case [RefreshArgument]:
                    Apply(ExplorerMenuAction.Refresh, CancellationToken.None);
                    break;
                case [MigrateArgument, var product, var component, var previous]:
                    Migrate(product, component, previous);
                    break;
                case [RemoveArgument or RestoreArgument, var id] when Guid.TryParseExact(id, "N", out _):
                    ChangeRegistration(args[0] == RemoveArgument ? ExplorerMenuAction.Uninstall : ExplorerMenuAction.Restore,
                        CancellationToken.None, undoId: id);
                    break;
                default:
                    Environment.ExitCode = 1;
                    break;
            }
        }
        catch (Exception)
        {
            Environment.ExitCode = 1;
        }
        return true;
    }

    private static void Migrate(string product, string component, string previous)
    {
        var current = Environment.ProcessPath;
        if (!IsExecutable(previous) || !IsExecutable(current) ||
            previous[1] != ':' || current[1] != ':' ||
            string.Equals(previous, current, StringComparison.OrdinalIgnoreCase)) return;

        // 提交时从安装登记反查本进程，便携副本不能仅凭旧路径调用迁移。
        if (!Guid.TryParseExact(product, "B", out _) || !Guid.TryParseExact(component, "B", out _)) return;
        var registered = new StringBuilder(current.Length + 1);
        var length = (uint)registered.Capacity;
        const int installedLocally = 3;
        if (MsiGetComponentPathW(product, component, registered, ref length) != installedLocally ||
            !string.Equals(registered.ToString(), current, StringComparison.OrdinalIgnoreCase)) return;

        // 旧版本已由 MSI 移除。旧位置仍有文件、目录或链接时，不能把其他副本当作本次升级。
        using var files = new FileSendSources();
        files.HoldParents(current, CancellationToken.None);
        files.HoldFile(current);
        try
        {
            for (var i = previous.IndexOf('\\', 3); i >= 0; i = previous.IndexOf('\\', i + 1))
            {
                var directory = previous[..i];
                if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
                files.HoldDirectory(directory);
            }
            File.GetAttributes(previous);
            return;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }

        // 三个入口各自核验、提交。同名冲突或目录权限异常只影响该项。
        TryMigrate(() => ChangeRegistration(ExplorerMenuAction.Migrate, CancellationToken.None, previous));
        TryMigrate(() => UserShortcut.Login.Migrate(previous));
        TryMigrate(() => UserShortcut.SendTo.Migrate(previous));

        static void TryMigrate(Action migrate)
        {
            try { migrate(); }
            catch (Exception) { Environment.ExitCode = 1; }
        }
    }

    internal static bool Apply(ExplorerMenuAction action, CancellationToken token) =>
        ChangeRegistration(action, token);

    private static bool ChangeRegistration(ExplorerMenuAction action, CancellationToken token,
        string? previousApplication = null, string? undoId = null)
    {
        token.ThrowIfCancellationRequested();
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        string? previous;
        using (var verb = user.OpenSubKey(VerbKey))
        using (var command = verb?.OpenSubKey("command"))
            previous = verb == null ? null : ReadOwner(verb, command);

        if (previous == null && action is not (ExplorerMenuAction.Enable or ExplorerMenuAction.Restore)) return false;
        var executable = Environment.ProcessPath;
        if (!IsApplication(executable)) throw new NotSupportedException();
        var current = string.Equals(previous, executable, StringComparison.OrdinalIgnoreCase);
        switch (action)
        {
            case ExplorerMenuAction.Migrate:
                if (!string.Equals(previous, previousApplication, StringComparison.OrdinalIgnoreCase)) return current;
                break;
            case ExplorerMenuAction.Uninstall:
                if (!current || undoId == null) return false;
                break;
            case ExplorerMenuAction.Restore:
                if (previous != null || undoId == null) return current;
                break;
            case ExplorerMenuAction.Refresh:
            case ExplorerMenuAction.Enable:
            case ExplorerMenuAction.Disable:
                if (previous != null && !current) throw new InvalidDataException();
                if (action == ExplorerMenuAction.Refresh || action == ExplorerMenuAction.Enable && current)
                    return current;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
        var enable = action is ExplorerMenuAction.Enable or ExplorerMenuAction.Migrate or ExplorerMenuAction.Restore;

        // 菜单和命令必须一起生效。事务内再次核对归属及新建结果，失败或取消时随句柄关闭回滚。
        using var files = new FileSendSources();
        files.HoldParents(executable, token);
        files.HoldFile(executable);
        using var root = user.Handle;
        using var transaction = ShellTransaction.Begin();
        if (undoId != null && !UpdateUndo(root, transaction, undoId, executable, enable)) return false;
        RejectRegistryLink(root, @"Software\Classes\*", transaction);
        RejectRegistryLink(root, @"Software\Classes\*\shell", transaction);
        using (var verb = OpenKey(root, VerbKey, transaction, out var created))
        using (var command = OpenKey(root, CommandKey, transaction, out var commandCreated))
        {
            if (created != (previous == null) || created != commandCreated ||
                !created && ReadOwner(verb, command) != previous)
                throw new InvalidDataException();
            if (enable)
            {
                verb.SetValue(Owner, executable);
                verb.SetValue(null, Caption);
                verb.SetValue("Icon", Icon(executable));
                verb.SetValue("MultiSelectModel", "Player");
                verb.SetValue("NeverDefault", "");
                command.SetValue(null, Command(executable));
            }
        }
        if (!enable)
        {
            DeleteKey(root, CommandKey, transaction);
            DeleteKey(root, VerbKey, transaction);
        }
        token.ThrowIfCancellationRequested();
        ShellTransaction.Commit(transaction);
        SHChangeNotify(0x08000000, 0, 0, 0); // SHCNE_ASSOCCHANGED
        return enable;
    }

    // 只存本次卸载的随机标识和程序路径摘要，与删除在同一事务中生效。提交后 MSI 清理该值。
    private static bool UpdateUndo(SafeRegistryHandle root, SafeFileHandle transaction, string id,
        string executable, bool restore)
    {
        using var undo = OpenKey(root, UndoKey, transaction, out _, volatileKey: true);
        var stamp = SHA256.HashData(Encoding.Unicode.GetBytes(executable.ToUpperInvariant()));
        var saved = undo.GetValue(id, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (restore)
        {
            if (saved is not byte[] bytes || !bytes.AsSpan().SequenceEqual(stamp)) return false;
            undo.DeleteValue(id);
        }
        else
        {
            if (saved != null) return false;
            undo.SetValue(id, stamp, RegistryValueKind.Binary);
        }
        return true;
    }

    private static string Icon(string executable) => $"\"{executable}\",0";
    private static string Command(string executable) => $"\"{executable}\" {UserShortcut.SendArgument} \"%1\"";

    // Shell 会替换命令模板中的百分号参数，程序路径不能引入额外占位符。
    private static bool IsApplication([NotNullWhen(true)] string? path) =>
        IsExecutable(path) && !path.Contains('%');

    private static bool IsExecutable([NotNullWhen(true)] string? path) =>
        path is { Length: > 0 and < 32767 } && DesktopLaunch.IsSelectionPath(path) &&
        string.Equals(Path.GetFileName(path), "OhMyHyperConnect.exe", StringComparison.OrdinalIgnoreCase);

    private static string ReadOwner(RegistryKey verb, RegistryKey? command)
    {
        // 除标记外还要求值类型、完整命令、图标和子键结构都匹配。保留任何混入其他内容的同名键。
        var executable = ReadString(verb, Owner);
        if (!IsApplication(executable) || verb.ValueCount != 5 || verb.SubKeyCount != 1 ||
            ReadString(verb, null) != Caption || ReadString(verb, "Icon") != Icon(executable) ||
            ReadString(verb, "MultiSelectModel") != "Player" || ReadString(verb, "NeverDefault") != "" ||
            command is not { ValueCount: 1, SubKeyCount: 0 } || ReadString(command, null) != Command(executable))
            throw new InvalidDataException();
        return executable;
    }

    private static string? ReadString(RegistryKey key, string? name) =>
        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value &&
        key.GetValueKind(name) == RegistryValueKind.String ? value : null;

    private static RegistryKey OpenKey(SafeRegistryHandle root, string path, SafeFileHandle transaction,
        out bool created, bool volatileKey = false)
    {
        RejectRegistryLink(root, path, transaction);
        var status = RegCreateKeyTransactedW(root, path, 0, 0, volatileKey ? 1u : 0u,
            RegistryRights.ReadKey | RegistryRights.SetValue, 0, out var handle, out var disposition, transaction, 0);
        if (status != 0) throw new Win32Exception(status);
        created = disposition == 1; // REG_CREATED_NEW_KEY
        return RegistryKey.FromHandle(handle, RegistryView.Registry64);
    }

    // 普通打开会沿注册表符号链接跳转。写入前在同一个事务中检查节点本身。
    private static void RejectRegistryLink(SafeRegistryHandle root, string path, SafeFileHandle transaction)
    {
        const uint openLink = 8;
        var status = RegOpenKeyTransactedW(root, path, openLink, RegistryRights.QueryValues,
            out var handle, transaction, 0);
        using (handle)
        {
            if (status is 2 or 3) return;
            if (status != 0) throw new Win32Exception(status);
            status = RegQueryValueExW(handle, "SymbolicLinkValue", 0, out _, 0, 0);
            if (status == 0) throw new InvalidDataException();
            if (status != 2) throw new Win32Exception(status);
        }
    }

    private static void DeleteKey(SafeRegistryHandle root, string path, SafeFileHandle transaction)
    {
        var status = RegDeleteKeyTransactedW(root, path, 0, 0, transaction, 0);
        if (status != 0) throw new Win32Exception(status);
    }

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MsiGetComponentPathW(string product, string component, StringBuilder path, ref uint length);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyTransactedW(SafeRegistryHandle parent, string path, uint options,
        RegistryRights access, out SafeRegistryHandle key, SafeFileHandle transaction, nint extended);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved,
        out uint type, nint data, nint size);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyTransactedW(SafeRegistryHandle parent, string path, uint reserved,
        nint keyClass, uint options, RegistryRights access, nint attributes, out SafeRegistryHandle key,
        out uint disposition, SafeFileHandle transaction, nint extended);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegDeleteKeyTransactedW(SafeRegistryHandle parent, string path, uint access,
        uint reserved, SafeFileHandle transaction, nint extended);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
