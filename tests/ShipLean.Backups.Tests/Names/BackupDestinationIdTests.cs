namespace ShipLean.Backups.Tests.Names;

[TestFixture]
public class BackupDestinationIdTests
{
    private static readonly S3DestinationConfig Bucket = new("eu-west-1", "https://ceph.example.test", "backups", "shiplean/", true, "AKIA1", "secret-1");

    // Stored on every run, so it is pinned: the SHA-256 of ["s3","https://ceph.example.test","backups","shiplean/"].
    [Test]
    public void DestinationId_WhenS3_ShouldMatchTodaysId()
    {
        var id = BackupDestinationId.Of(new BackupDestinationConfig("s3", Bucket));

        id.ShouldBe("4e2ed231bfd08a1ca345d67785746ea22be326a498e53f522ceb6e87db6bc922");
    }

    [Test]
    public void DestinationId_WhenS3HasNoEndpoint_ShouldUseTheRegion()
    {
        var id = BackupDestinationId.Of(new BackupDestinationConfig("s3", Bucket with { EndpointUrl = null, Prefix = "" }));

        id.ShouldBe("3d2ef50311ad5c32b045e735c6d476cd9191b4da10b380ce0654eb33abc360e2");
    }

    [Test]
    public void DestinationId_WhenKeysChange_ShouldStaySame()
    {
        var before = BackupDestinationId.Of(new BackupDestinationConfig("s3", Bucket));

        var after = BackupDestinationId.Of(new BackupDestinationConfig("s3", Bucket with { AccessKeyId = "AKIA2", SecretKey = "secret-2" }));

        after.ShouldBe(before);
        after.ShouldMatch("^[0-9a-f]{64}$");
    }

    [Test]
    public void DestinationId_WhenBucketChanges_ShouldChange()
    {
        var before = BackupDestinationId.Of(new BackupDestinationConfig("s3", Bucket));

        var after = BackupDestinationId.Of(new BackupDestinationConfig("s3", Bucket with { Bucket = "backups-2" }));

        after.ShouldNotBe(before);
    }

    // The SHA-256 of ["folder","/mnt/backups"].
    [TestCase("/mnt/backups")]
    [TestCase("/mnt/backups/")]
    [TestCase("/mnt/other/../backups")]
    [Platform("Linux")]
    public void DestinationId_WhenFolder_ShouldHashTheFullPath(string path)
    {
        var id = BackupDestinationId.Of(new BackupDestinationConfig("folder", null, new FolderDestinationConfig(path)));

        id.ShouldBe("1321c975448ee1099482c90dde285823149e3ad96f3dd80211f03bdfc80479fd");
    }

    [TestCase("s3")]
    [TestCase("folder")]
    [TestCase("ftp")]
    public void DestinationId_WhenSettingsAreMissing_ShouldThrow(string provider)
    {
        Should.Throw<ArgumentException>(() => BackupDestinationId.Of(new BackupDestinationConfig(provider, null)));
    }
}
