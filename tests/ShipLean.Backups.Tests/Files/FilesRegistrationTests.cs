using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Registration;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Files;

[TestFixture]
public class FilesRegistrationTests
{
    // An app that copies no files registers no source, and must still start.
    [Test]
    public async Task Add_WhenNoFileSourceIsRegistered_ShouldStillBuildTheCopier()
    {
        var services = new ServiceCollection();
        var options = new BackupsOptions("my-app", "My App", "MYAPP_BACKUP_");
        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IBackupCipher, PassThroughBackupCipher>();
        services.AddLogging();
        var builder = new BackupsBuilder(services, options);
        NamesRegistration.Add(builder);

        FilesRegistration.Add(builder);

        using var provider = (ServiceProvider)new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true })
            .CreateServiceProvider(services);
        var copier = provider.GetRequiredService<IBackupFileCopier>();
        var result = await copier.CopyAsync(new InMemoryBackupDestination(), "", 1, "passphrase", CancellationToken.None);
        result.ShouldBe(new FileCopyResult(0, 0, 0, 0));
    }
}
