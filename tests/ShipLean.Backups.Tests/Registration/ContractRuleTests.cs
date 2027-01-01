namespace ShipLean.Backups.Tests.Registration;

public class ContractRuleTests
{
    [Test]
    public void FileRules_WhenRemovingAndKeepingOldCopies_ShouldThrow()
    {
        Should.Throw<ArgumentException>(() => new BackupFileRules(
            FileCopyMode.OneObjectPerFile, newPassphrase: NewPassphraseRule.KeepOldCopies, removeUnusedGenerations: true));
    }

    [Test]
    public void Configs_WhenPrinted_ShouldHideSecrets()
    {
        var s3 = new S3DestinationConfig("us-east-1", null, "bucket", "prefix/", false, "key-id", "s3-secret-value");
        var destination = new BackupDestinationConfig(BackupDestinationConfig.S3Provider, s3);
        var config = new BackupConfig(true, destination, "0 3 * * *", 7, true, "passphrase-value", 1, DateTimeOffset.UnixEpoch);

        var printed = $"{s3} {destination} {config}";

        printed.ShouldContain("bucket");
        printed.ShouldNotContain("s3-secret-value");
        printed.ShouldNotContain("passphrase-value");
    }
}
