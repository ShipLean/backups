using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ShipLean.Backups.Registration;

internal static class NamesRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        builder.Services.TryAddSingleton<BackupObjectNames>();
        builder.Services.TryAddSingleton<BackupTempFiles>();
    }
}
