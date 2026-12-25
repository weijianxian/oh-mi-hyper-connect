using System.Security.Cryptography;
using System.Text;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

public sealed class CloudLocationStore : ICloudLocationStore
{
    private readonly string _directory;

    public CloudLocationStore() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "OhMyHyperConnect", "Cloud"))
    {
    }

    internal CloudLocationStore(string directory) => _directory = directory;

    private ProtectedCloudFile<string> Location(string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var purpose = SHA256.HashData(Encoding.UTF8.GetBytes($"OhMyHyperConnect.Cloud.Root.v1\0{accountId}"));
        return new(_directory, $"root-{Convert.ToHexStringLower(purpose)}.dpapi", purpose, 256 * 1024);
    }

    public Task<string?> LoadAsync(string accountId, CancellationToken cancellationToken) =>
        Location(accountId).ReadAsync(cancellationToken);

    public Task SaveAsync(string accountId, string? folder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var location = Location(accountId);
        if (folder != null) return location.SaveAsync(folder, cancellationToken);
        location.Delete();
        return Task.CompletedTask;
    }
}
