using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Cli;

// A store over InMemoryBackupFiles that does something of the test's on each put, before the put, and counts disposals.
public sealed class ProbeTarget(InMemoryBackupFiles files, Action<string> onPut) : IBackupFileTarget, IAsyncDisposable
{
    public int Disposed { get; private set; }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => files.ExistsAsync(key, cancellationToken);

    public Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        onPut(key);
        return files.PutAsync(key, content, contentType, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Disposed++;
        return ValueTask.CompletedTask;
    }
}
