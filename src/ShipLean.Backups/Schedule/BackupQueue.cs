using System.Threading.Channels;

namespace ShipLean.Backups.Schedule;

// The hand-off from the trigger or the poller to BackupWorker: begun runs, in order. Only one run holds the lock at a
// time, so it rarely holds more than one.
public sealed class BackupQueue
{
    private readonly Channel<BackupRunRequest> _runs = Channel.CreateUnbounded<BackupRunRequest>();

    // False only once the queue is closed (the worker has stopped).
    public bool TryEnqueue(BackupRunRequest request) => _runs.Writer.TryWrite(request);

    public ValueTask<BackupRunRequest> ReadAsync(CancellationToken cancellationToken) => _runs.Reader.ReadAsync(cancellationToken);

    public bool TryRead(out BackupRunRequest request)
    {
        if (_runs.Reader.TryRead(out var read))
        {
            request = read;
            return true;
        }
        request = null!;
        return false;
    }

    // No more runs are accepted: TryEnqueue returns false from now on.
    public void Close() => _runs.Writer.TryComplete();
}
