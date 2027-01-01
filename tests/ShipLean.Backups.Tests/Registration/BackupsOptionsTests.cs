using Microsoft.Extensions.DependencyInjection;

namespace ShipLean.Backups.Tests.Registration;

public class BackupsOptionsTests
{
    [TestCase("MyApp")]
    [TestCase("my app")]
    [TestCase("my_app")]
    [TestCase("")]
    public void AddBackups_WhenProductHasCapitals_ShouldThrow(string product)
    {
        var services = new ServiceCollection();

        Should.Throw<ArgumentException>(() => services.AddBackups(new BackupsOptions(product, "My App", "MYAPP_BACKUP_")));
    }

    [Test]
    public void AddBackups_WhenSettingsPrefixEmpty_ShouldThrow()
    {
        var services = new ServiceCollection();

        Should.Throw<ArgumentException>(() => services.AddBackups(new BackupsOptions("my-app", "My App", "")));
    }

    [Test]
    public void Options_WhenCopiedWithABadValue_ShouldThrow()
    {
        var options = new BackupsOptions("my-app-2", "My App", "MYAPP_BACKUP_");

        Should.Throw<ArgumentException>(() => options with { Product = "My-App" });
        Should.Throw<ArgumentException>(() => options with { SettingsPrefix = "" });
    }
}
