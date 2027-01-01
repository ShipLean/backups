namespace ShipLean.Backups;

// ---------- C5 Settings snapshot. The app reads and decrypts its own settings row; null means nothing was ever saved.
public sealed record BackupConfig(
    bool Enabled, BackupDestinationConfig Destination, string Cron, int KeepCount, bool IncludeFiles, string Passphrase,
    int PassphraseGeneration, DateTimeOffset UpdatedAt)
{
    public override string ToString() =>
        $"BackupConfig {{ Enabled = {Enabled}, Destination = {Destination}, Cron = {Cron}, KeepCount = {KeepCount}, IncludeFiles = {IncludeFiles}, Passphrase = ***, PassphraseGeneration = {PassphraseGeneration}, UpdatedAt = {UpdatedAt:O} }}";
}
