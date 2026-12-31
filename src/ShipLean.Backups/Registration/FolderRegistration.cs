using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ShipLean.Backups.Destinations.Folder;

namespace ShipLean.Backups.Registration;

internal static class FolderRegistration
{
    public static void Add(BackupsBuilder builder) =>
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IBackupDestinationProvider, FolderBackupDestinationProvider>());
}
