using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OhMyHyperConnect.Shell;

// 菜单注册和快捷方式迁移各自提交。提交前关闭最后一个事务句柄会自动回滚。
internal static class ShellTransaction
{
    internal static SafeFileHandle Begin()
    {
        var transaction = CreateTransaction(0, 0, 0, 0, 0, 5000, 0);
        if (!transaction.IsInvalid) return transaction;
        var error = Marshal.GetLastWin32Error();
        transaction.Dispose();
        throw new Win32Exception(error);
    }

    internal static void Commit(SafeFileHandle transaction)
    {
        if (!CommitTransaction(transaction)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("ktmw32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateTransaction(nint attributes, nint unitOfWork, uint options,
        uint isolationLevel, uint isolationFlags, uint timeout, nint description);

    [DllImport("ktmw32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);
}
