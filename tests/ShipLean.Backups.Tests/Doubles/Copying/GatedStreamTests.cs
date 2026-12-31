using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Doubles.Copying;

public class GatedStreamTests
{
    [Test]
    public async Task Read_WhenNoBytesAreAskedFor_ShouldReturnZeroAndKeepItsByte()
    {
        using var gated = new GatedStream();

        var none = await gated.ReadAsync(Memory<byte>.Empty);
        var first = await gated.ReadAsync(new byte[1]);

        none.ShouldBe(0);
        first.ShouldBe(1);
    }

    [Test]
    public async Task Read_WhenCancelledWhileWaiting_ShouldThrowOperationCanceled()
    {
        using var gated = new GatedStream();
        using var cancel = new CancellationTokenSource();
        await gated.ReadExactlyAsync(new byte[1]);
        var waiting = gated.ReadAsync(new byte[1], cancel.Token).AsTask();
        await gated.Paused;

        // A read that ignores the token is released after a while, so the test fails and doesn't hang.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var release = limit.Token.Register(gated.Release);
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        limit.IsCancellationRequested.ShouldBeFalse();
    }
    [Test]
    public async Task Read_WhenReleasedAfterACancel_ShouldStillThrowOperationCanceled()
    {
        using var gated = new GatedStream();
        using var cancel = new CancellationTokenSource();
        await gated.ReadExactlyAsync(new byte[1]);
        await cancel.CancelAsync();
        gated.Release();

        await Should.ThrowAsync<OperationCanceledException>(() => gated.ReadAsync(new byte[1], cancel.Token).AsTask());
    }
}
