namespace ShipLean.Backups.Destinations.Folder;

// Makes folder destinations. Any other provider is a BackupDestinationException.
public sealed class FolderBackupDestinationProvider(BackupsOptions options, TimeProvider timeProvider) : IBackupDestinationProvider
{
    public string Provider => BackupDestinationConfig.FolderProvider;

    public IBackupDestination Create(BackupDestinationConfig config)
    {
        if (!string.Equals(config.Provider, Provider, StringComparison.Ordinal))
        {
            throw new BackupDestinationException($"There is no backup destination provider '{config.Provider}'.");
        }

        var folder = config.Folder;
        if (string.IsNullOrWhiteSpace(folder?.Path))
        {
            throw new BackupDestinationException("The folder backup destination needs a folder.");
        }

        return new FolderBackupDestination(folder, options, timeProvider);
    }
}
