namespace ShipLean.Backups.Destinations;

// Makes the destination a config names, with the registered provider of that name.
public sealed class BackupDestinationFactory(IEnumerable<IBackupDestinationProvider> providers) : IBackupDestinationFactory
{
    public IBackupDestination Create(BackupDestinationConfig config)
    {
        var provider = providers.FirstOrDefault(p => string.Equals(p.Provider, config.Provider, StringComparison.Ordinal))
            ?? throw new BackupDestinationException($"There is no backup destination provider '{config.Provider}'.");
        return provider.Create(config);
    }
}
