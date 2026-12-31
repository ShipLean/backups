using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Locking;

namespace ShipLean.Backups.Tests.Locking;

public class LockRegistrationTests
{
    [Test]
    public void UsePostgres_WhenAdded_ShouldRegisterThePostgresLock()
    {
        var services = new ServiceCollection();

        services.AddBackups(Options()).UsePostgres(_ => "Host=localhost");

        using var provider = (ServiceProvider)new DefaultServiceProviderFactory().CreateServiceProvider(services);
        provider.GetRequiredService<IBackupLock>().ShouldBeOfType<PostgresBackupLock>();
    }

    [Test]
    public void UseSqlite_WhenAdded_ShouldRegisterOneInProcessLock()
    {
        var services = new ServiceCollection();

        services.AddBackups(Options()).UseSqlite(_ => "Data Source=app.db");

        using var provider = (ServiceProvider)new DefaultServiceProviderFactory().CreateServiceProvider(services);
        var backupLock = provider.GetRequiredService<IBackupLock>();
        backupLock.ShouldBeOfType<InProcessBackupLock>();
        provider.GetRequiredService<IBackupLock>().ShouldBeSameAs(backupLock);
    }

    private static BackupsOptions Options() => new("my-app", "My App", "MYAPP_BACKUP_");
}
