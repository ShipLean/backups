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

        await cancel.CancelAsync();
        // Released afterwards, so a read that ignores the token ends instead of hanging the test.
        gated.Release();

        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
    }
}
