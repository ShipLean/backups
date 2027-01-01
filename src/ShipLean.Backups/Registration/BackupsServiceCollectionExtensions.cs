using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ShipLean.Backups.Registration;

namespace ShipLean.Backups;

public static class BackupsServiceCollectionExtensions
{
    // Registers everything that has a default. The builder's Use methods add the app's part.
    public static BackupsBuilder AddBackups(this IServiceCollection services, BackupsOptions options)
    {
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);

        var builder = new BackupsBuilder(services, options);
        CipherRegistration.Add(builder);
        NamesRegistration.Add(builder);
        S3Registration.Add(builder);
        FolderRegistration.Add(builder);
        PostgresRegistration.Add(builder);
        SqliteRegistration.Add(builder);
        FilesRegistration.Add(builder);
        LockRegistration.Add(builder);
        JobRegistration.Add(builder);
        RunsRegistration.Add(builder);
        ScheduleRegistration.Add(builder);
        RulesRegistration.Add(builder);
        return builder;
    }
}
