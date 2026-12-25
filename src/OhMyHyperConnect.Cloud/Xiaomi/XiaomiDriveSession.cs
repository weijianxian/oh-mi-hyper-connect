namespace OhMyHyperConnect.Cloud;

internal sealed record XiaomiDriveSession(
    string UserId, string ServiceToken, DateTimeOffset? ServiceExpires,
    string? PassToken, DateTimeOffset? PassExpires)
{
    public override string ToString() => nameof(XiaomiDriveSession);

    internal void Validate()
    {
        if (string.IsNullOrEmpty(UserId) || UserId.Length > 32 || !UserId.All(char.IsAsciiDigit) ||
            UserId.All(c => c == '0') || !IsToken(ServiceToken) || PassToken is not null && !IsToken(PassToken))
            throw new InvalidDataException("小米云盘授权凭据格式无效。");
    }

    private static bool IsToken(string? text) => text is { Length: > 0 and <= 8192 } &&
        text.All(c => c is >= '!' and <= '~' and not (';' or ',' or '"' or '\\'));
}

internal sealed class XiaomiDriveSessionStore(string directory)
{
    private readonly ProtectedCloudFile<XiaomiDriveSession> _file = new(
        directory, "session.dpapi", "OhMyHyperConnect.Cloud.Xiaomi.v1"u8.ToArray(), 64 * 1024);

    internal async Task<XiaomiDriveSession?> ReadAsync(CancellationToken token)
    {
        var session = await _file.ReadAsync(token).ConfigureAwait(false);
        session?.Validate();
        return session;
    }

    internal Task SaveAsync(XiaomiDriveSession session, CancellationToken token)
    {
        session.Validate();
        return _file.SaveAsync(session, token);
    }

    internal void Delete() => _file.Delete();
}
