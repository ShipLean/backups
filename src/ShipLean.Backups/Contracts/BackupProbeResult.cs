namespace ShipLean.Backups;

public sealed record BackupProbeResult(bool Ok, string? Step, string Message)
{
    public const string WriteStep = "write";
    public const string ReadStep = "read";
    public const string DeleteStep = "delete";
}
