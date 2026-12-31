namespace ShipLean.Backups.Tests.Destinations.Folder;

// The destination asks the time when its list comes to a partial file, so this runs an action in the middle of a list.
internal sealed class HookedClock(Action first) : TimeProvider
{
    private Action? _first = first;

    public override DateTimeOffset GetUtcNow()
    {
        Interlocked.Exchange(ref _first, null)?.Invoke();
        return System.GetUtcNow();
    }
}
