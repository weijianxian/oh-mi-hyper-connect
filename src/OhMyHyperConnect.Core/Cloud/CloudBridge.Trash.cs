namespace OhMyHyperConnect.Core.Cloud;

public sealed partial class CloudBridge
{
    public bool SupportsTrash => drive is ICloudTrash;

    public async Task<CloudTrashPage> ListTrashAsync(CloudTrashSource source, CloudTrashPage? previous,
        CancellationToken cancellationToken)
    {
        if (drive is not ICloudTrash service) throw new NotSupportedException();
        if (previous != null && (previous.Source != source || !previous.HasMore))
            throw new CloudItemAccessException();

        LoginSession session;
        lock (_gate) session = _session ?? throw new CloudLoginRequiredException();
        CloudTrashPage? result = null;
        try
        {
            await RunAsync(async token =>
            {
                if (!ReferenceEquals(session, _session)) throw new OperationCanceledException();
                if (source == CloudTrashSource.Drive && Status.IsRootProtected)
                    throw new CloudEncryptionException(isRoot: true);
                using var request = session.Link(token);
                result = await service.ListTrashAsync(source, previous, request.Token).ConfigureAwait(false);
                request.Token.ThrowIfCancellationRequested();
                if (source == CloudTrashSource.Drive && Status.IsRootProtected)
                    throw new CloudEncryptionException(isRoot: true);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (CloudLoginRequiredException)
        {
            if (!Status.IsSignedIn) AuthorizationExpired?.Invoke();
            throw;
        }
        return result ?? throw new InvalidDataException();
    }
}
