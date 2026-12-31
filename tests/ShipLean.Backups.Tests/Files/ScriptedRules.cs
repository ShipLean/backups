using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Files;

// A source whose rules say something else than the versions it gives.
internal sealed class ScriptedRules(InMemoryBackupFiles inner, BackupFileRules rules) : IBackupFileSource
{
    public BackupFileRules Rules => rules;

    public IAsyncEnumerable<BackupFile> ListAsync(CancellationToken cancellationToken) => inner.ListAsync(cancellationToken);

    public IAsyncEnumerable<string> ListDeletedAsync(CancellationToken cancellationToken) => inner.ListDeletedAsync(cancellationToken);

    public Task<BackupFileContent?> OpenAsync(string key, CancellationToken cancellationToken) => inner.OpenAsync(key, cancellationToken);
}
