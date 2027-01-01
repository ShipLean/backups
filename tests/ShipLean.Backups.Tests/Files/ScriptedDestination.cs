using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Files;

// Forwards to the in-memory destination, records what was asked of it and fails what a test tells it to.
internal sealed class ScriptedDestination(InMemoryBackupDestination inner) : IBackupDestination
{
    private readonly List<string> _writes = [];
    private readonly HashSet<string> _failingDeletes = [];

    // Every put and delete asked for, in order.
    public IReadOnlyList<string> Writes => _writes;

    public int ExistsCalls { get; private set; }

    private readonly List<string> _listed = [];

    public int ListCalls => _listed.Count;

    // Every prefix listed, in order.
    public IReadOnlyList<string> Listed => _listed;

    // Puts of these keys go well and are lost, as when a drive is away for a moment.
    public ISet<string> LosesPutsOf { get; } = new HashSet<string>(StringComparer.Ordinal);

    // Runs before each delete.
    public Action<string> Deleting { get; set; } = _ => { };

    public void FailDeleteOf(string key) => _failingDeletes.Add(key);

    public void Recover() => _failingDeletes.Clear();

    public void Forget()
    {
        _writes.Clear();
        _listed.Clear();
    }

    public Task PutAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        _writes.Add($"put {key}");
        return LosesPutsOf.Contains(key) ? Task.CompletedTask : inner.PutAsync(key, content, cancellationToken);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        ExistsCalls++;
        return inner.ExistsAsync(key, cancellationToken);
    }

    // Takes no notice of a cancellation, so that a test sees whether the caller stops by itself.
    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Deleting(key);
        _writes.Add($"delete {key}");
        return _failingDeletes.Contains(key)
            ? throw new BackupDestinationException($"Could not delete {key}.")
            : inner.DeleteAsync(key, CancellationToken.None);
    }

    public IAsyncEnumerable<BackupObject> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        _listed.Add(prefix);
        return inner.ListAsync(prefix, cancellationToken);
    }

    public Task<BackupProbeResult> ProbeAsync(CancellationToken cancellationToken) => inner.ProbeAsync(cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
