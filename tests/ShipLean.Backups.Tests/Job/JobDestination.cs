using System.Runtime.CompilerServices;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Job;

// The in-memory destination with a hook before each step, and lists that can leave objects out.
internal sealed class JobDestination(InMemoryBackupDestination inner) : IBackupDestination
{
    private readonly List<string> _puts = [];
    private readonly List<string> _deletes = [];

    public IReadOnlyList<string> Puts => _puts;

    public IReadOnlyList<string> Deletes => _deletes;

    public Action<string> Putting { get; set; } = _ => { };

    // Runs once an object is stored.
    public Action<string> Stored { get; set; } = _ => { };

    public Action<string> Deleting { get; set; } = _ => { };

    public Action<string> Listing { get; set; } = _ => { };

    public Func<string, bool> Hidden { get; set; } = _ => false;

    // Forgets the faults a test set.
    public void Recover()
    {
        Putting = _ => { };
        Stored = _ => { };
        Deleting = _ => { };
        Listing = _ => { };
        Hidden = _ => false;
    }

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        Putting(key);
        _puts.Add(key);
        await inner.PutAsync(key, content, cancellationToken);
        Stored(key);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => inner.ExistsAsync(key, cancellationToken);

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Deleting(key);
        _deletes.Add(key);
        await inner.DeleteAsync(key, cancellationToken);
    }

    public async IAsyncEnumerable<BackupObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Listing(prefix);
        await foreach (var stored in inner.ListAsync(prefix, cancellationToken))
        {
            if (!Hidden(stored.Key))
            {
                yield return stored;
            }
        }
    }

    public Task<BackupProbeResult> ProbeAsync(CancellationToken cancellationToken) => inner.ProbeAsync(cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
