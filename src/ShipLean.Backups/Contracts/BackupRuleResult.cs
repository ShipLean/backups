namespace ShipLean.Backups;

// Error is null when the value is accepted. Look at Error, not Value: a refused number has Value 0.
public sealed record BackupRuleResult<T>(T? Value, BackupSettingsError? Error)
{
    // The value may be a passphrase or hold a secret key: it is never printed.
    public override string ToString() => Error is null ? "Accepted" : $"Refused {{ {Error} }}";
}
