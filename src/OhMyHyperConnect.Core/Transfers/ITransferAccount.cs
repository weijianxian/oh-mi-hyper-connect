namespace OhMyHyperConnect.Core.Transfers;

public sealed record AccountProfile(string Nickname, ReadOnlyMemory<byte> Avatar);

/// <summary>Manages the local identity used by the transfer transport.</summary>
public interface ITransferAccount
{
    Task<bool> RestoreAsync(CancellationToken cancellationToken);
    Task SignInAsync(Func<ReadOnlyMemory<byte>, Task> showQrCode, CancellationToken cancellationToken);
    Task<AccountProfile?> GetProfileAsync(CancellationToken cancellationToken);
    void SignOut();
}
