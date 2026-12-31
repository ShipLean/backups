namespace ShipLean.Backups.Job;

// What the backup job logs in place of an exception it can't vouch for: the type name and the stack trace, never the
// message or inner exceptions, which may hold a connection string or another secret. The exceptions whose contracts
// promise a secret-free message (a file key is an id the app made; IOException's message names a path) keep their
// message, but not what is inside them: the promise doesn't cover that.
public sealed class WithheldException : Exception
{
    private readonly string? _stackTrace;

    private WithheldException(Exception original)
        : base(IsTrusted(original)
            ? $"{original.GetType().FullName}: {original.Message}"
            : $"{original.GetType().FullName} (its message is withheld from the log: it may hold a secret)")
        => _stackTrace = original.StackTrace;

    public override string? StackTrace => _stackTrace;

    public static bool IsTrusted(Exception exception) =>
        exception is DatabaseCopyException or BackupDestinationException or BackupFileUnreadableException or IOException;

    // The exception itself when all of it can be logged, otherwise a WithheldException standing in for it.
    public static Exception Loggable(Exception exception) =>
        IsTrusted(exception) && exception.InnerException is null ? exception : new WithheldException(exception);

    public override string ToString() => $"{GetType().FullName}: {Message}{Environment.NewLine}{StackTrace}";
}
