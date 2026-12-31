namespace ShipLean.Backups;

// Exactly the settings object that Provider names is set.
public sealed record BackupDestinationConfig(string Provider, S3DestinationConfig? S3, FolderDestinationConfig? Folder = null)
{
    public const string S3Provider = "s3";
    public const string FolderProvider = "folder";
    public string Prefix => S3?.Prefix ?? "";
}
