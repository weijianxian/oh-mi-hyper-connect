using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace OhMyHyperConnect.Shell;

/// <summary>只管理当前 Windows 用户、指向当前程序且参数匹配的快捷方式。</summary>
internal sealed class UserShortcut(Environment.SpecialFolder folder, string argument)
{
    internal const string LoginArgument = "--startup";
    internal const string SendArgument = "--send-to";
    internal static readonly UserShortcut Login = new(Environment.SpecialFolder.Startup, LoginArgument);
    internal static readonly UserShortcut SendTo = new(Environment.SpecialFolder.SendTo, SendArgument);

    private static string Executable => Environment.ProcessPath ?? throw new IOException();

    private string GetPath(bool create)
    {
        var directory = Environment.GetFolderPath(folder, create
            ? Environment.SpecialFolderOption.Create : Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(directory)) throw new IOException();
        return Path.Combine(directory, "Oh My Hyper Connect.lnk");
    }

    internal bool IsEnabled()
    {
        var path = GetPath(create: false);
        if (!File.Exists(path)) return false;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();

        var link = (IShellLink)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(path, 0);
            var target = new StringBuilder(260);
            var arguments = new StringBuilder(1024);
            link.GetPath(target, target.Capacity, 0, 4); // SLGP_RAWPATH，不查找已移动的目标。
            link.GetArguments(arguments, arguments.Capacity);
            if (!string.Equals(target.ToString(), Executable, StringComparison.OrdinalIgnoreCase) ||
                arguments.ToString() != argument) throw new IOException();
            return true;
        }
        finally { Marshal.ReleaseComObject(link); }
    }

    internal void SetEnabled(bool enabled)
    {
        if (IsEnabled() == enabled) return;
        var path = GetPath(enabled);
        if (!enabled)
        {
            File.Delete(path);
            return;
        }

        if (Executable.Length >= 260) throw new PathTooLongException();
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        var link = (IShellLink)new ShellLink();
        try
        {
            link.SetPath(Executable);
            link.SetArguments(argument);
            link.SetWorkingDirectory(AppContext.BaseDirectory);
            ((IPersistFile)link).Save(temporary, false);
            File.Move(temporary, path);
        }
        finally
        {
            Marshal.ReleaseComObject(link);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, nint data, uint flags);
        void GetIDList(out nint id);
        void SetIDList(nint id);
        void GetDescription(nint text, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory(nint directory, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort key);
        void SetHotkey(ushort key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation(nint path, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
