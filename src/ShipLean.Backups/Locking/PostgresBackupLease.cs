using System.Data;
using Npgsql;

namespace ShipLean.Backups.Locking;

// Every check interval the lease checks on its own connection that it still holds the lock; when the check fails, Lost is
// cancelled and stays cancelled. Disposing it unlocks and closes the connection.
internal sealed class PostgresBackupLease : IBackupLease
{
    private readonly NpgsqlConnection _connection;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _checkInterval;
    // One command at a time: the loss check and EnsureHeldAsync share the connection. Never disposed, so that a call
    // that comes as the lease is released gets its turn and is told so.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _checks;
    private int _released;
    private bool _closed;

    public PostgresBackupLease(NpgsqlConnection connection, TimeProvider clock, TimeSpan checkInterval)
    {
        _connection = connection;
        _clock = clock;
        _checkInterval = checkInterval;
        Lost = _lost.Token;
        _checks = CheckEveryIntervalAsync();
    }

    // Kept, so that it can still be read after the lease is disposed.
    public CancellationToken Lost { get; }

    public async Task EnsureHeldAsync(CancellationToken cancellationToken)
    {
        try
        {
            await CheckHeldAsync(cancellationToken);
        }
        catch (BackupLeaseLostException)
        {
            // Outside the gate, so that what reacts to the loss can use the lease.
            await _lost.CancelAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 1)
        {
            return;
        }

        await _stop.CancelAsync();
        // Whatever the checks ran into, the connection still has to be closed.
        await _checks.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await CloseAsync();
        _stop.Dispose();
        _lost.Dispose();
    }

    private bool IsOpen => _connection.FullState == ConnectionState.Open;

    // Throws BackupLeaseLostException unless this connection still holds the lock. An error that leaves the connection
    // open passes through.
    private async Task CheckHeldAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (Lost.IsCancellationRequested)
            {
                throw new BackupLeaseLostException("The backup lease was lost.");
            }

            if (!IsOpen)
            {
                throw new BackupLeaseLostException("The backup lease was lost: its connection closed.");
            }

            if (!await BackupAdvisoryLock.AskAsync(BackupAdvisoryLock.HeldByThisSessionSql, _connection, cancellationToken))
            {
                throw new BackupLeaseLostException("The backup lease was lost: its connection no longer holds the lock.");
            }
        }
        catch (NpgsqlException exception) when (!IsOpen)
        {
            throw new BackupLeaseLostException("The backup lease was lost: its connection closed.", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Unlocks first, so a start right after this sees the lock free: closing alone releases it only once the server
    // notices the session ended.
    private async Task CloseAsync()
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            _closed = true;
            if (IsOpen)
            {
                await using var unlock = BackupAdvisoryLock.Command(BackupAdvisoryLock.UnlockSql, _connection);
                await unlock.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
        catch (NpgsqlException)
        {
            // Closing below ends the session, and the lock with it.
        }
        finally
        {
            await _connection.DisposeAsync();
            _gate.Release();
        }
    }

    // A failed check (any error as much as a missing lock) counts as lost; only disposing stops the checks quietly.
    private async Task CheckEveryIntervalAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(_checkInterval, _clock, _stop.Token);
                await EnsureHeldAsync(_stop.Token);
            }
        }
        catch (Exception) when (!_stop.IsCancellationRequested)
        {
            await _lost.CancelAsync();
        }
    }
}
