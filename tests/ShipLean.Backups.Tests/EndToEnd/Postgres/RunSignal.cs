using System.Threading.Channels;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// The app's observer: tells a test when a run has ended.
public sealed class RunSignal : IBackupObserver
{
    private readonly Channel<BackupRunFinished> _finished = Channel.CreateUnbounded<BackupRunFinished>();

    public void RunFinished(BackupRunFinished finished) => _finished.Writer.TryWrite(finished);

    public async Task<BackupRunFinished> NextAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        return await _finished.Reader.ReadAsync(limit.Token);
    }

    public bool HasMore => _finished.Reader.TryPeek(out _);
}
