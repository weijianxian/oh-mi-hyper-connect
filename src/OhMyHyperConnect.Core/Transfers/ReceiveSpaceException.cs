namespace OhMyHyperConnect.Core.Transfers;

public sealed class ReceiveSpaceException(bool checkFailed = false) : IOException(checkFailed
    ? "无法检查接收位置的可用空间，请检查文件夹权限或更换接收位置。"
    : "接收位置的可用空间不足，请清理磁盘或更换接收位置。");
