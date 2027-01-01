namespace ShipLean.Backups;

// OpenAsync gave nothing for a listed key and the source's rule is FailRun. The key is an id the app made, not a secret.
public sealed class BackupFileUnreadableException(string key) : Exception($"File '{key}' is listed but can't be read.")
{
    public string Key { get; } = key;
}
