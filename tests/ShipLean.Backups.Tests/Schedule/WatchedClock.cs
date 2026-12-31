using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace ShipLean.Backups.Tests.Schedule;

// A FakeTimeProvider seen through one service: each one-shot timer it creates (a Task.Delay) is reported with its length,
// so a test knows how far the service's loop has come. Several clocks can share one FakeTimeProvider.
public sealed class WatchedClock(FakeTimeProvider time) : TimeProvider
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly Channel<TimeSpan> _sleeps = Channel.CreateUnbounded<TimeSpan>();

    // Sleeps started and not yet consumed by NextSleepAsync.
    public int UnreadSleeps => _sleeps.Reader.Count;

    public override DateTimeOffset GetUtcNow() => time.GetUtcNow();

    public override long GetTimestamp() => time.GetTimestamp();

    public override long TimestampFrequency => time.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => time.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = time.CreateTimer(callback, state, dueTime, period);
        if (period == Timeout.InfiniteTimeSpan && dueTime != Timeout.InfiniteTimeSpan)
        {
            _sleeps.Writer.TryWrite(dueTime);
        }
        return timer;
    }

    // The next sleep the service starts (they are consumed in order), or a TimeoutException after 30 s.
    public async Task<TimeSpan> NextSleepAsync()
    {
        using var limit = new CancellationTokenSource(Limit);
        try
        {
            return await _sleeps.Reader.ReadAsync(limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            throw new TimeoutException($"No sleep started within {Limit.TotalSeconds:0} s.");
        }
    }
}
