using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ShipLean.Backups.Destinations;
using ShipLean.Backups.Destinations.S3;

namespace ShipLean.Backups.Registration;

internal static class S3Registration
{
    public static void Add(BackupsBuilder builder)
    {
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IBackupDestinationProvider, S3BackupDestinationProvider>());
        builder.Services.TryAddSingleton<IBackupDestinationFactory, BackupDestinationFactory>();
    }
}
