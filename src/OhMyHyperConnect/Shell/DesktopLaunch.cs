using System.Runtime.InteropServices;
using Microsoft.Windows.AppLifecycle;
using OhMyHyperConnect.Core.Cloud;
using Windows.ApplicationModel.Activation;

namespace OhMyHyperConnect.Shell;

internal sealed record DesktopLaunch(bool Startup, string[] Paths)
{
    internal const int MaxPaths = 1000;
    internal const int MaxPathCharacters = 2 * 1024 * 1024;
    internal const string TooManyPaths = "所选项目过多或路径过长，请分批选择，每批最多 1000 项。";
    private const int MaxCommandLength = 32767;
    private const string InvalidSelection = "无法识别所选项目，请在资源管理器中重新选择文件或文件夹。";

    internal string? Error { get; private init; }

    internal static DesktopLaunch FromRedirect(AppActivationArguments activation)
    {
        if (activation.Kind == ExtendedActivationKind.StartupTask) return new(true, []);
        if (activation.Kind != ExtendedActivationKind.Launch || activation.Data is not ILaunchActivatedEventArgs launch ||
            string.IsNullOrWhiteSpace(launch.Arguments)) return new(false, []);

        // 重定向时当前进程命令行仍是第一次启动的参数。按 Windows 文件名引号规则拆分本次参数。
        var command = launch.Arguments;
        if (command.Length > MaxCommandLength) return Invalid(TooManyPaths);
        if (command.Contains('\0') || command.AsSpan().Count('"') % 2 != 0) return Invalid(InvalidSelection);
        var argv = CommandLineToArgvW(command.TrimStart(), out var count);
        if (argv == 0) return Invalid(InvalidSelection);
        try
        {
            if (count > MaxPaths + 2) return Invalid(TooManyPaths);
            var args = new string[count];
            for (var i = 0; i < count; ++i)
                args[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
            return Parse(args);
        }
        finally { LocalFree(argv); }
    }

    internal static DesktopLaunch Parse(string[] args)
    {
        // AppInstance 的 Launch 参数可能带有程序名。只在命令之前识别它，路径中的同名文件照常保留。
        var start = args.Length > 0 && Environment.ProcessPath is { } exe &&
            (string.Equals(args[0], exe, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(args[0], Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
        if (start >= args.Length) return new(false, []);
        if (args[start] == UserShortcut.LoginArgument && args.Length == start + 1) return new(true, []);
        if (args[start] != UserShortcut.SendArgument) return new(false, []);

        var count = args.Length - start - 1;
        if (count == 0) return Invalid(InvalidSelection);
        if (count > MaxPaths) return Invalid(TooManyPaths);
        var paths = new string[count];
        var characters = 0;
        for (var i = 0; i < count; i++)
        {
            var path = args[start + 1 + i];
            if (string.IsNullOrWhiteSpace(path)) return Invalid(InvalidSelection);
            if (path.Length > MaxCommandLength) return Invalid(TooManyPaths);
            characters += path.Length;
            if (characters > MaxPathCharacters) return Invalid(TooManyPaths);
            path = Path.TrimEndingDirectorySeparator(path.Replace('/', Path.DirectorySeparatorChar));
            if (!IsSelectionPath(path)) return Invalid(InvalidSelection);
            paths[i] = path;
        }
        return new(false, paths);
    }

    // 这里只检查语法。文件存在性、身份和权限由用户打开预览时统一核对。
    internal static bool IsSelectionPath(string path)
    {
        var unc = path.StartsWith(@"\\", StringComparison.Ordinal);
        if (!unc && (path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != Path.DirectorySeparatorChar)) return false;
        var parts = path[(unc ? 2 : 3)..].Split(Path.DirectorySeparatorChar);
        return (!unc || parts.Length >= 3) && parts.All(CloudEntry.IsValidName);
    }

    private static DesktopLaunch Invalid(string message) => new(false, []) { Error = message };

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
