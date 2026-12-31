namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// Makes two hosts read the schedule's cursor before either has moved it, and holds the second until the test lets it go
// on with what it read. Without this, which of them gets to an occurrence first is chance.
public sealed class Rendezvous
{
    private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _reads;
    private int _held;

    public bool Armed { get; set; }

    public int Reads => Volatile.Read(ref _reads);

    public int Held => Volatile.Read(ref _held);

    public void Release() => _released.TrySetResult();

    public async Task<DateTimeOffset?> PassAsync(DateTimeOffset? read)
    {
        Interlocked.Increment(ref _reads);
        if (!Armed)
        {
            return read;
        }

        var number = Interlocked.Increment(ref _held);
        if (number == 1)
        {
            await _both.Task;
        }
        else if (number == 2)
        {
            _both.TrySetResult();
            await _released.Task;
        }

        return read;
    }
}
