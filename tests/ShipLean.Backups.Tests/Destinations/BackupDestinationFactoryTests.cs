using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Destinations;
using ShipLean.Backups.Destinations.S3;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Destinations;

public class BackupDestinationFactoryTests
{
    private static readonly BackupsOptions Options = new("my-app", "My App", "MYAPP_BACKUP_");
    private static readonly S3DestinationConfig S3 = new("eu-west-1", null, "b", "", false, null, null);

    [Test]
    public void Factory_WhenProviderUnknown_ShouldThrowDestinationException()
    {
        var factory = new BackupDestinationFactory([new S3BackupDestinationProvider(Options), new OtherProvider()]);

        var thrown = Should.Throw<BackupDestinationException>(() => factory.Create(new BackupDestinationConfig("ftp", null)));

        thrown.Message.ShouldBe("There is no backup destination provider 'ftp'.");
    }

    [Test]
    public async Task Factory_WhenTwoProviders_ShouldPickByName()
    {
        var other = new OtherProvider();
        var factory = new BackupDestinationFactory([new S3BackupDestinationProvider(Options), other]);

        await using var s3 = factory.Create(new BackupDestinationConfig(BackupDestinationConfig.S3Provider, S3));
        await using var picked = factory.Create(new BackupDestinationConfig("other", null));

        s3.ShouldBeOfType<S3BackupDestination>();
        picked.ShouldBeSameAs(other.Destination);
    }

    [Test]
    public void Create_WhenNoS3Settings_ShouldThrow()
    {
        var provider = new S3BackupDestinationProvider(Options);

        var thrown = Should.Throw<BackupDestinationException>(
            () => provider.Create(new BackupDestinationConfig(BackupDestinationConfig.S3Provider, null)));

        thrown.Message.ShouldBe("The s3 backup destination has no S3 settings.");
    }

    [TestCase("", "eu-west-1")]
    [TestCase("b", " ")]
    public void Create_WhenNoBucketOrRegion_ShouldThrow(string bucket, string region)
    {
        var provider = new S3BackupDestinationProvider(Options);
        var config = new BackupDestinationConfig(BackupDestinationConfig.S3Provider, S3 with { Bucket = bucket, Region = region });

        var thrown = Should.Throw<BackupDestinationException>(() => provider.Create(config));

        thrown.Message.ShouldBe("The s3 backup destination needs a bucket and a region.");
    }

    [Test]
    public void Create_WhenAnotherProvidersConfig_ShouldThrow()
    {
        var provider = new S3BackupDestinationProvider(Options);

        var thrown = Should.Throw<BackupDestinationException>(() => provider.Create(new BackupDestinationConfig("folder", S3)));

        thrown.Message.ShouldBe("There is no backup destination provider 'folder'.");
    }

    [Test]
    public void AddBackups_WhenResolved_ShouldOfferS3ThroughTheFactory()
    {
        var services = new ServiceCollection();

        services.AddBackups(Options);
        services.AddBackups(Options);

        using var provider = (ServiceProvider)new DefaultServiceProviderFactory().CreateServiceProvider(services);
        provider.GetServices<IBackupDestinationProvider>().Count(p => p.Provider == BackupDestinationConfig.S3Provider).ShouldBe(1);
        provider.GetRequiredService<IBackupDestinationFactory>().ShouldBeOfType<BackupDestinationFactory>();
    }

    private sealed class OtherProvider : IBackupDestinationProvider
    {
        public InMemoryBackupDestination Destination { get; } = new();

        public string Provider => "other";

        public IBackupDestination Create(BackupDestinationConfig config) => Destination;
    }
}
