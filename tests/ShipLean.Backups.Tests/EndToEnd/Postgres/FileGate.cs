using System.Collections.Concurrent;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// Lets a test hold a run at the moment it opens a file, and see which files it opened.
public sealed class FileGate
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly ConcurrentQueue<string> _opened = new();

    public bool Closed { get; set; }

    public IReadOnlyCollection<string> Opened => _opened;

    // Done once a run is held.
    public Task Reached => _reached.Task;

    // Done once the held run is told to stop.
    public Task Cancelled => _cancelled.Task;

    public void Release() => _released.TrySetResult();

    public async Task PassAsync(string key, CancellationToken cancellationToken)
    {
        _opened.Enqueue(key);
        if (!Closed)
        {
            return;
        }

        await using var told = cancellationToken.Register(() => _cancelled.TrySetResult());
        _reached.TrySetResult();
        await _released.Task;
    }
}
