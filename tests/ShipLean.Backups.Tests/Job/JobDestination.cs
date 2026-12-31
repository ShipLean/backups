using System.Runtime.CompilerServices;

namespace ShipLean.Backups.Tests.Job;

// The in-memory destination with a hook before each step, and lists that can leave objects out.
internal sealed class JobDestination(IBackupDestination behind) : IBackupDestination
{
    private readonly List<string> _puts = [];
    private readonly List<string> _deletes = [];

    // What it passes on to: the in-memory destination unless a test puts a real one here.
    public IBackupDestination Behind { get; set; } = behind;

    public int Disposals { get; private set; }

    public IReadOnlyList<string> Puts => _puts;

    public IReadOnlyList<string> Deletes => _deletes;

    public Action<string> Putting { get; set; } = _ => { };

    // Runs once an object is stored.
    public Action<string> Stored { get; set; } = _ => { };

    public Action<string> Checking { get; set; } = _ => { };

    public Action<string> Deleting { get; set; } = _ => { };

    public Action<string> Listing { get; set; } = _ => { };

    public Func<string, bool> Hidden { get; set; } = _ => false;

    // Forgets the faults a test set.
    public void Recover()
    {
        Putting = _ => { };
        Stored = _ => { };
        Checking = _ => { };
        Deleting = _ => { };
        Listing = _ => { };
        Hidden = _ => false;
    }

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        Putting(key);
        _puts.Add(key);
        await Behind.PutAsync(key, content, cancellationToken);
        Stored(key);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        Checking(key);
        return Behind.ExistsAsync(key, cancellationToken);
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Deleting(key);
        _deletes.Add(key);
        await Behind.DeleteAsync(key, cancellationToken);
    }

    public async IAsyncEnumerable<BackupObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Listing(prefix);
        await foreach (var stored in Behind.ListAsync(prefix, cancellationToken))
        {
            if (!Hidden(stored.Key))
            {
                yield return stored;
            }
        }
    }

    public Task<BackupProbeResult> ProbeAsync(CancellationToken cancellationToken) => Behind.ProbeAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        Disposals++;
        return ValueTask.CompletedTask;
    }
}
