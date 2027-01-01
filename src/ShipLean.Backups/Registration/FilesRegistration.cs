using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ShipLean.Backups.Registration;

internal static class FilesRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        builder.Services.TryAddSingleton<IBackupFileCopier, BackupFileCopier>();
    }
}
