using System.Security.Cryptography;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed partial class XiaomiLyraClient
{
    private const ulong RemoteFileChannelInvalidService = 52017;
    private const ulong RemoteFileChannelNotSupported = 52020;
    private const ulong ServiceNotRegistered = 15021;
    private static readonly uint[] RemoteFileTrustLevels =
    [
        XiaomiLyraProtocol.PairTrust,
        XiaomiLyraProtocol.SharedTrust,
        XiaomiLyraProtocol.SameGroupTrust
    ];

    internal async Task RunRemoteFilesAsync(TransferDevice device, IProgress<RemoteFileAccess> progress,
        Func<IRemoteFileSource, CancellationToken, Task> browse, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_publishReceive || _account.DeviceType != XiaomiLyraProtocol.PcDeviceType ||
            _networking?.Auth?.Complete != true || _peerType == XiaomiLyraProtocol.OtherPcDeviceType ||
            PeerFullId == _account.FullId || device.Id != $"{_endpoint}/{PeerFullId}" ||
            device.StableId != device.Id && device.StableId != PeerFullId)
            throw new TransferDeviceUnavailableException();

        await using var channel = await OpenRemoteFileControlAsync(token);
        var control = new XiaomiRemoteFileControl(channel, _account.ShortId, _peerShort, PeerFullId, progress);
        var grant = await control.AuthorizeAsync(token);
        progress.Report(RemoteFileAccess.OpeningShare);

        using var receiver = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var access = CancellationTokenSource.CreateLinkedTokenSource(token);
        var watch = control.WatchAsync(access, receiver.Token);
        try
        {
            using var share = new XiaomiRemoteFileShare(_localIp, _endpoint.Address, grant);
            share.UseRoot(0, access.Token);
            var source = new RemoteFileSource(this, control, share);
            await browse(source, access.Token);
        }
        finally
        {
            if (access.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // 收到撤权时先终止读取，再等控制通道发完回执并上报具体原因。
                await watch;
            }
            else
            {
                await receiver.CancelAsync();
                await watch.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task<IXiaomiMediaChannel> OpenRemoteFileControlAsync(CancellationToken token)
    {
        try
        {
            return await OpenRemoteFileWithTrustAsync(XiaomiRemoteFileControl.Service,
                (trust, attempt) => OpenMediaAsync(XiaomiRemoteFileControl.Service, trust, [], attempt), token);
        }
        catch (XiaomiServiceRejectedException error)
        {
            throw new RemoteFileException(error.Status switch
            {
                RemoteFileChannelInvalidService or RemoteFileChannelNotSupported => "手机未提供文件服务。",
                ServiceNotRegistered => "手机未注册跨设备文件服务（15021）。请在手机「设备互联 → 跨设备文件」中查看是否有「附近电脑可访问本机文件」开关。",
                15014 => "手机无法识别文件连接协议（15014）。",
                _ => $"手机拒绝了文件连接（{error.Status}），请检查互联互通设置和权限。"
            });
        }
    }

    internal static Task<T> OpenRemoteFileWithTrustAsync<T>(string service,
        Func<uint, CancellationToken, Task<T>> open, CancellationToken token) =>
        OpenWithTrustAsync(service, RemoteFileTrustLevels, open, token);

    private sealed class RemoteFileSource(XiaomiLyraClient owner, XiaomiRemoteFileControl control,
        XiaomiRemoteFileShare share) : IRemoteFilePreviewSource
    {
        public IReadOnlyList<string> Roots => share.Roots;

        public Task<RemoteFileListing> ListAsync(int rootIndex, RemoteFileEntry? folder, RemoteFileCategory category,
            CancellationToken token)
        {
            if (category == RemoteFileCategory.Folders) return Task.FromResult(share.List(rootIndex, folder, token));
            if (rootIndex != 0 || folder != null) throw new InvalidDataException();
            share.UseRoot(rootIndex, token);
            return owner.ReadRemoteFileCategoryAsync(control, category, token);
        }

        public Task<string> DownloadAsync(int rootIndex, RemoteFileEntry file, string directory,
            IProgress<long> progress, CancellationToken token) =>
            share.DownloadAsync(rootIndex, file, directory, progress, token);

        public Task<int> ReadPreviewAsync(int rootIndex, RemoteFileEntry file, Memory<byte> destination,
            CancellationToken token) => Task.FromResult(share.ReadPreview(rootIndex, file, destination, token));
    }

    private async Task<(XiaomiLogical Logical, uint SdkId, ushort Port, byte[] Key)> OpenRemoteFileIndexAsync(
        uint trust, CancellationToken token)
    {
        var logical = await OpenLogicalAsync(XiaomiRemoteFileControl.IndexService, trust, [], token);
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(token, logical.Closed);
            var (sdkId, port, key) = await StartSdkAsync(logical, setup.Token);
            return (logical, sdkId, port, key);
        }
        catch
        {
            await TryCloseLogicalAsync(logical);
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    // 控制通道获准后，仅按用户选择请求单个分类。每次使用新数据通道，避免取消后旧流串入下一次。
    private async Task<RemoteFileListing> ReadRemoteFileCategoryAsync(XiaomiRemoteFileControl control,
        RemoteFileCategory category, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var (logical, sdkId, port, key) = await OpenRemoteFileWithTrustAsync(
                XiaomiRemoteFileControl.IndexService, OpenRemoteFileIndexAsync, timeout.Token);
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, logical.Closed);
                // 分类流含 FromFile、State、Data 三种 SDK 包，普通媒体通道只交付 FromBytes。
                await using var link = new XiaomiKcpLink(_localIp, _endpoint.Address, port);
                var index = new XiaomiRemoteFileIndex(link, key);
                await index.AssociateAsync(sdkId, request.Token);
                int type = category switch
                {
                    RemoteFileCategory.Images => 1,
                    RemoteFileCategory.Videos => 2,
                    RemoteFileCategory.Documents => 3,
                    RemoteFileCategory.Audio => 4,
                    RemoteFileCategory.Archives => 5,
                    _ => throw new ArgumentOutOfRangeException(nameof(category))
                };
                string id = FormattableString.Invariant($"type_{type}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
                return await control.QueryCategoryAsync(type, id, index, request.Token);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                await TryCloseLogicalAsync(logical);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("读取手机分类超时。");
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or OperationCanceledException or InvalidDataException or System.Text.Json.JsonException)
        {
            throw new RemoteFileException("无法读取手机的分类清单，可按文件夹浏览。");
        }
    }
}
