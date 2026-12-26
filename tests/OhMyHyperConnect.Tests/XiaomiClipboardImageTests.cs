using System.Threading.Channels;
using Google.Protobuf;
using OhMyHyperConnect.Transfer.Protocol;
using static OhMyHyperConnect.Transfer.Protocol.XiaomiClipboardProtocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiClipboardImageTests
{
    [TestMethod]
    public async Task ReceiverWaitsForPeerCompletionBeforeSendingItsOwnCompletion()
    {
        var image = Convert.FromHexString("89504E470D0A1A0A00010203");
        byte[] key = [.. Enumerable.Repeat((byte)0x5A, 32)];
        var media = new TestClipboardMedia(key, 7, image.Length);
        await media.EnqueueAsync(XiaomiClipboardImageFrames.Offer(image.Length));
        await media.EnqueueAsync(XiaomiClipboardImageFrames.Data(0, image));

        var fetching = XiaomiClipboardImages.FetchAsync(
            media,
            new Advertisement(7, -1, null, ImageIndex: 0, ImageMime: PngMime),
            CancellationToken.None);

        await media.AcceptedSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreNotSame(fetching, await Task.WhenAny(fetching, Task.Delay(100)));
        Assert.IsFalse(media.CompletionSent.Task.IsCompleted,
            "接收端必须在字节收齐后等待手机终态。");

        await media.EnqueueAsync(XiaomiClipboardImageFrames.Event(0, XiaomiClipboardImageFrames.Completed));
        var result = await fetching.WaitAsync(TimeSpan.FromSeconds(5));
        await media.CompletionSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(result);
        CollectionAssert.AreEqual(image, result.Image.ToArray());
    }

    private sealed class TestClipboardMedia : IXiaomiMediaChannel, IXiaomiClipboardMedia
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly byte[] _key;
        private readonly byte[] _listing;
        private readonly XiaomiLyraMedia.Reader _reader = new();

        internal TestClipboardMedia(byte[] key, uint sequence, int size)
        {
            _key = key;
            _listing = new ClipboardImageControl
            {
                Kind = 3,
                Listing = new ClipboardImageListing
                {
                    Sequence = sequence,
                    Entries =
                    {
                        new ClipboardImageEntry
                        {
                            Index = 0,
                            Metadata = new ClipboardImageMetadata
                            {
                                Name = ByteString.CopyFromUtf8("clipboard.png"),
                                Size = (ulong)size
                            }
                        }
                    }
                }
            }.ToByteArray();
            ClipboardPackets = new XiaomiClipboardPackets(
                _reader, key, new SemaphoreSlim(1, 1), RecordPacket, ReceivePacket, CancellationToken.None);
        }

        internal TaskCompletionSource<XiaomiSdkPacket> CompletionSent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<XiaomiSdkPacket> AcceptedSent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public XiaomiClipboardPackets ClipboardPackets { get; }

        internal async Task EnqueueAsync(byte[] plaintext) =>
            await _incoming.Writer.WriteAsync(XiaomiLyraMedia.Encrypt(_key, plaintext));

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken, bool waitForAck = true) =>
            Task.CompletedTask;

        public Task<byte[]> ReceiveAsync(CancellationToken cancellationToken) => Task.FromResult(_listing);

        private Task RecordPacket(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken, bool waitForAck)
        {
            var packet = _reader.Read(_key, frame.Span) ??
                throw new AssertFailedException("测试发送了无法解析的 SDK 帧。");
            if (XiaomiClipboardImageFrames.IsEvent(packet, 0, XiaomiClipboardImageFrames.Accepted))
                AcceptedSent.TrySetResult(packet);
            if (XiaomiClipboardImageFrames.IsEvent(packet, 0, XiaomiClipboardImageFrames.Completed))
                CompletionSent.TrySetResult(packet);
            return Task.CompletedTask;
        }

        private async Task<byte[]> ReceivePacket(CancellationToken cancellationToken) =>
            await _incoming.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
