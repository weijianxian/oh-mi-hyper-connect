using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OhMyHyperConnect.Cloud;

// 依据 Windows SDK 10.0.26100 的 cfapi.h、ntstatus.h 和 Microsoft Learn 独立声明 x64 ABI。
// https://learn.microsoft.com/windows/win32/api/cfapi/
// 交叉核对过 CfSharp 4d14960（MirrorPulse Team，Apache-2.0）的原生布局，无源码或二进制依赖。
internal static unsafe partial class CloudFilesNative
{
    internal const int NotUnderSyncRoot = unchecked((int)0x80070186);
    internal const int NotCloudSyncRoot = unchecked((int)0x80070195);
    internal const int NotCloudFile = unchecked((int)0x80070178);
    internal const uint StandardInfo = 1;
    internal const uint BlockSelfImplicitHydration = 8;
    internal const uint CreateStopOnError = 1;
    internal const uint DisableOnDemandPopulation = 1;
    internal const uint MarkInSync = 2;
    internal const uint UpdateVerifyAndMarkInSync = 3;

    internal static void Check(int result, string operation)
    {
        if (result < 0)
            throw new IOException($"{operation}失败（0x{result:X8}）。", Marshal.GetExceptionForHR(result));
    }

    internal enum ProviderStatus : uint { Idle = 1, PopulateNamespace = 2, Error = 0xC0000002 }

    // STANDARD_INFO 的末尾是可变长字节串。只接纳本实现的固定长度标识。
    [StructLayout(LayoutKind.Explicit, Size = 1096)]
    internal struct RootInfo
    {
        [FieldOffset(0)] public long FileId;
        [FieldOffset(8)] public ushort Hydration;
        [FieldOffset(12)] public ushort Population;
        [FieldOffset(20)] public uint HardLink;
        [FieldOffset(1052)] public uint IdentityLength;
        [FieldOffset(1056)] public fixed byte Identity[CloudFilesSnapshot.RootIdentityLength];
    }

    [StructLayout(LayoutKind.Explicit, Size = 64 + CloudFilesSnapshot.FileIdentityLength)]
    internal struct PlaceholderInfo
    {
        [FieldOffset(0)] public long OnDiskSize;
        [FieldOffset(16)] public long ModifiedSize;
        [FieldOffset(24)] public long PropertiesSize;
        [FieldOffset(32)] public uint PinState;
        [FieldOffset(36)] public uint InSync;
        [FieldOffset(40)] public long FileId;
        [FieldOffset(48)] public long RootFileId;
        [FieldOffset(56)] public uint IdentityLength;
        [FieldOffset(60)] public fixed byte Identity[CloudFilesSnapshot.FileIdentityLength];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Metadata
    {
        public long Created;
        public long Accessed;
        public long Written;
        public long Changed;
        private uint _attributes;
        public FileAttributes Attributes { readonly get => (FileAttributes)_attributes; set => _attributes = (uint)value; }
        public long Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Placeholder
    {
        public char* Name;
        public Metadata Metadata;
        public byte* Identity;
        public uint IdentityLength;
        public uint Flags;
        public int Result;
        public long CreateUsn;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CallbackRegistration
    {
        public int Type;
        public delegate* unmanaged[Stdcall]<CallbackInfo*, CallbackRange*, void> Callback;
    }

    [StructLayout(LayoutKind.Explicit, Size = 152)]
    internal struct CallbackInfo
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(8)] public long Connection;
        [FieldOffset(16)] public nint Context;
        [FieldOffset(48)] public long RootFileId;
        [FieldOffset(56)] public byte* RootIdentity;
        [FieldOffset(64)] public uint RootIdentityLength;
        [FieldOffset(72)] public long FileId;
        [FieldOffset(80)] public long FileSize;
        [FieldOffset(88)] public byte* FileIdentity;
        [FieldOffset(96)] public uint FileIdentityLength;
        [FieldOffset(112)] public long Transfer;
        [FieldOffset(144)] public long Request;
    }

    // FetchData.Required* 和 Cancel.FetchData 的共同前缀。
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal struct CallbackRange
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(8)] public uint Flags;
        [FieldOffset(16)] public long Offset;
        [FieldOffset(24)] public long Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Operation
    {
        public uint Size;
        public uint Type;
        public long Connection;
        public long Transfer;
        public nint CorrelationVector;
        public nint SyncStatus;
        public long Request;
    }

    // ParamSize 必须恰为联合体偏移 + sizeof(TransferData)。
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct TransferData
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(8)] public uint Flags;
        [FieldOffset(12)] public CloudFileStatus Status;
        [FieldOffset(16)] public byte* Buffer;
        [FieldOffset(24)] public long Offset;
        [FieldOffset(32)] public long Length;
    }

    [LibraryImport("CldApi.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfUnregisterSyncRoot(string path);

    [LibraryImport("CldApi.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfConnectSyncRoot(string path, CallbackRegistration* callbacks, nint context,
        uint flags, out long connection);

    [LibraryImport("CldApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfDisconnectSyncRoot(long connection);

    [LibraryImport("CldApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfUpdateSyncProviderStatus(long connection, ProviderStatus status);

    [LibraryImport("CldApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfGetSyncRootInfoByHandle(SafeFileHandle handle, uint kind, out RootInfo info,
        uint size, out uint returned);

    [LibraryImport("CldApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfGetPlaceholderInfo(SafeFileHandle handle, uint kind, out PlaceholderInfo info,
        uint size, out uint returned);

    [LibraryImport("CldApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial uint CfGetPlaceholderStateFromAttributeTag(uint attributes, uint reparseTag);

    [LibraryImport("CldApi.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfCreatePlaceholders(string directory, ref Placeholder placeholder,
        uint count, uint flags, out uint processed);

    [LibraryImport("CldApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfUpdatePlaceholder(SafeFileHandle handle, in Metadata metadata, byte* identity,
        uint identityLength, nint ranges, uint rangeCount, uint flags, nint updateUsn, nint overlapped);

    [LibraryImport("CldApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfConvertToPlaceholder(SafeFileHandle handle, byte* identity, uint length,
        uint flags, nint usn, nint overlapped);

    [LibraryImport("CldApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfExecute(in Operation operation, ref TransferData parameters);

    [LibraryImport("CldApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int CfReportProviderProgress(long connection, long transfer, long total, long completed);

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    internal struct HandleInfo
    {
        [FieldOffset(0)] private uint _attributes;
        public readonly FileAttributes Attributes => (FileAttributes)_attributes;
        [FieldOffset(32)] public uint SizeHigh;
        [FieldOffset(36)] public uint SizeLow;
        [FieldOffset(40)] public uint Links;
        [FieldOffset(44)] public uint IndexHigh;
        [FieldOffset(48)] public uint IndexLow;

        public readonly long FileId => ((long)IndexHigh << 32) | IndexLow;
        public readonly long Size => ((long)SizeHigh << 32) | SizeLow;
        public readonly bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TagInfo
    {
        private uint _attributes;
        public readonly FileAttributes Attributes => (FileAttributes)_attributes;
        public uint ReparseTag;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security,
        FileMode disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out TagInfo info,
        uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int GetStreamInfo(SafeFileHandle handle, int kind, byte* buffer, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial int SetFileInformationByHandle(SafeFileHandle handle, int kind, in int delete, uint size);
}
