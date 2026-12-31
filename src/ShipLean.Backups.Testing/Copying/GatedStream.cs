namespace ShipLean.Backups.Testing.Copying;

// A write that stays unfinished: yields one byte, then waits to be released before ending; Paused completes once the
// reader is waiting.
public sealed class GatedStream : ForwardOnlyStream
{
    private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _gaveByte;

    public Task Paused => _paused.Task;

    public void Release() => _release.TrySetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_gaveByte)
        {
            _gaveByte = true;
            buffer.Span[0] = (byte)'y';
            return 1;
        }

        _paused.TrySetResult();
        await _release.Task;
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
}
