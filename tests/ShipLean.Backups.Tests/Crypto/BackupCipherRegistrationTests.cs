using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Crypto;
using ShipLean.Backups.Registration;

namespace ShipLean.Backups.Tests.Crypto;

[TestFixture]
public class BackupCipherRegistrationTests
{
    [Test]
    public void Cipher_WhenHostBuilt_ShouldBeAesGcm()
    {
        var services = new ServiceCollection();

        services.AddBackups(CipherTestOptions.ShipLean);

        using var provider = (ServiceProvider)new DefaultServiceProviderFactory().CreateServiceProvider(services);
        provider.GetRequiredService<IBackupCipher>().ShouldBeOfType<AesGcmBackupCipher>();
    }

    [Test]
    public void Create_WhenNoContainerIsBuilt_ShouldBeAesGcm()
    {
        CipherRegistration.Create(CipherTestOptions.ShipLean).ShouldBeOfType<AesGcmBackupCipher>();
    }
}
