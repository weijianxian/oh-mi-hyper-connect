using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class XiaomiRemoteFileTests
{
    private const string Service = "com.milink.service:DistributedFile";

    [TestMethod]
    public async Task TrustLadderEscalatesOnlyOnStatus52019()
    {
        var trusts = new List<uint>();

        uint result = await XiaomiLyraClient.OpenRemoteFileWithTrustAsync(Service,
            (trust, _) =>
            {
                trusts.Add(trust);
                if (trust != XiaomiLyraProtocol.SameGroupTrust)
                    throw new XiaomiServiceRejectedException(Service, 52019);
                return Task.FromResult(trust);
            }, CancellationToken.None);

        Assert.AreEqual(XiaomiLyraProtocol.SameGroupTrust, result);
        CollectionAssert.AreEqual(new[]
        {
            XiaomiLyraProtocol.PairTrust,
            XiaomiLyraProtocol.SharedTrust,
            XiaomiLyraProtocol.SameGroupTrust
        }, trusts);
    }

    [TestMethod]
    [DataRow(15014UL)]
    [DataRow(15021UL)]
    [DataRow(52017UL)]
    [DataRow(52020UL)]
    [DataRow(521UL)]
    [DataRow(0UL)]
    public async Task TrustLadderDoesNotRetryOtherRejectionStatuses(ulong status)
    {
        int attempts = 0;

        var error = await Assert.ThrowsExactlyAsync<XiaomiServiceRejectedException>(() =>
            XiaomiLyraClient.OpenRemoteFileWithTrustAsync(Service,
                (_, _) =>
                {
                    attempts++;
                    return Task.FromException<uint>(new XiaomiServiceRejectedException(Service, status));
                }, CancellationToken.None));

        Assert.AreEqual(status, error.Status);
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task TrustLadderStopsAfterThreeMismatches()
    {
        var trusts = new List<uint>();

        var error = await Assert.ThrowsExactlyAsync<XiaomiServiceRejectedException>(() =>
            XiaomiLyraClient.OpenRemoteFileWithTrustAsync(Service,
                (trust, _) =>
                {
                    trusts.Add(trust);
                    return Task.FromException<uint>(new XiaomiServiceRejectedException(Service, 52019));
                }, CancellationToken.None));

        Assert.AreEqual(52019UL, error.Status);
        CollectionAssert.AreEqual(new[]
        {
            XiaomiLyraProtocol.PairTrust,
            XiaomiLyraProtocol.SharedTrust,
            XiaomiLyraProtocol.SameGroupTrust
        }, trusts);
    }

    [TestMethod]
    public async Task TrustLadderDoesNotRetryTimeoutUnknownOrOtherServiceFailure()
    {
        var failures = new Exception[]
        {
            new OperationCanceledException(),
            new TimeoutException(),
            new IOException(),
            new InvalidDataException(),
            new XiaomiServiceRejectedException("com.milink.service:other", 52019)
        };
        foreach (var failure in failures)
        {
            int attempts = 0;
            Exception? caught = null;
            try
            {
                await XiaomiLyraClient.OpenRemoteFileWithTrustAsync(Service,
                    (_, _) =>
                    {
                        attempts++;
                        return Task.FromException<uint>(failure);
                    }, CancellationToken.None);
            }
            catch (Exception error)
            {
                caught = error;
            }
            Assert.AreSame(failure, caught);
            Assert.AreEqual(1, attempts);
        }
    }

    [TestMethod]
    public async Task CancellationWhileClosingRejectedChannelStopsTrustRetry()
    {
        using var stop = new CancellationTokenSource();
        int attempts = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            XiaomiLyraClient.OpenRemoteFileWithTrustAsync<uint>(Service, (trust, _) =>
            {
                attempts++;
                stop.Cancel();
                throw new XiaomiServiceRejectedException(Service, 52019);
            }, stop.Token));
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task EachServiceOpenStartsItsOwnTrustLadder()
    {
        var first = new List<uint>();
        var second = new List<uint>();

        await XiaomiLyraClient.OpenRemoteFileWithTrustAsync(Service,
            (trust, _) =>
            {
                first.Add(trust);
                if (trust != XiaomiLyraProtocol.SharedTrust)
                    throw new XiaomiServiceRejectedException(Service, 52019);
                return Task.FromResult(trust);
            }, CancellationToken.None);
        await XiaomiLyraClient.OpenRemoteFileWithTrustAsync(Service,
            (trust, _) =>
            {
                second.Add(trust);
                if (trust != XiaomiLyraProtocol.SameGroupTrust)
                    throw new XiaomiServiceRejectedException(Service, 52019);
                return Task.FromResult(trust);
            }, CancellationToken.None);

        CollectionAssert.AreEqual(new[]
        {
            XiaomiLyraProtocol.PairTrust,
            XiaomiLyraProtocol.SharedTrust
        }, first);
        CollectionAssert.AreEqual(new[]
        {
            XiaomiLyraProtocol.PairTrust,
            XiaomiLyraProtocol.SharedTrust,
            XiaomiLyraProtocol.SameGroupTrust
        }, second);
    }
}
