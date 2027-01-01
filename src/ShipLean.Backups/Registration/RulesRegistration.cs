using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Rules;

namespace ShipLean.Backups.Registration;

internal static class RulesRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        builder.Services.AddSingleton<IBackupCron, BackupCron>();
        builder.Services.AddSingleton<BackupSettingsRules>();
    }
}
