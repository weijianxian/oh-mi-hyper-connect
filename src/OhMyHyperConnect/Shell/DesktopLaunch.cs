using System.Runtime.InteropServices;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace OhMyHyperConnect.Shell;

internal sealed record DesktopLaunch(bool Startup, string[] Paths)
{
    internal static DesktopLaunch FromRedirect(AppActivationArguments activation)
    {
        if (activation.Kind == ExtendedActivationKind.StartupTask) return new(true, []);
        if (activation.Kind != ExtendedActivationKind.Launch || activation.Data is not ILaunchActivatedEventArgs launch ||
            string.IsNullOrWhiteSpace(launch.Arguments)) return new(false, []);

        // 重定向时当前进程命令行仍是第一次启动的参数。按 Windows 文件名引号规则拆分本次参数。
        var argv = CommandLineToArgvW(launch.Arguments.TrimStart(), out var count);
        if (argv == 0) return new(false, []);
        try
        {
            var args = new string[count];
            for (var i = 0; i < count; ++i)
                args[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
            return Parse(args);
        }
        finally { LocalFree(argv); }
    }

    internal static DesktopLaunch Parse(string[] args)
    {
        var start = args.Length > 0 && string.Equals(Path.GetFileName(args[0]),
            Path.GetFileName(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (start >= args.Length) return new(false, []);
        return args[start] switch
        {
            UserShortcut.LoginArgument when args.Length == start + 1 => new(true, []),
            UserShortcut.SendArgument => new(false, args[(start + 1)..]),
            _ => new(false, [])
        };
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
