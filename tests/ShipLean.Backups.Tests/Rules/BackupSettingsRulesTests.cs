using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ShipLean.Backups.Registration;
using ShipLean.Backups.Rules;

namespace ShipLean.Backups.Tests.Rules;

// What an app's Backups page may save, field by field.
[TestFixture]
public class BackupSettingsRulesTests
{
    private const string Endpoint = "https://ceph.example.internal:7480";

    private static readonly DateTimeOffset Now = new(2026, 10, 24, 14, 0, 0, TimeSpan.Zero);

    private static readonly S3DestinationConfig Valid = new("eu-west-1", null, "team-backups", "prod/", false, "AKIAEXAMPLE", "secret/key+1");

    private static BackupSettingsRules Rules() => new(new BackupCron(new FakeTimeProvider(Now)));

    private static BackupRuleResult<BackupDestinationConfig> S3(S3DestinationConfig s3)
        => BackupSettingsRules.Destination(new BackupDestinationConfig(BackupDestinationConfig.S3Provider, s3));

    private static BackupRuleResult<BackupDestinationConfig> Folder(string path)
        => BackupSettingsRules.Destination(
            new BackupDestinationConfig(BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig(path)));

    private static IEnumerable<TestCaseData> RefusedS3()
    {
        TestCaseData Case(string name, string field, S3DestinationConfig s3)
            => new TestCaseData(s3, field).SetName($"Destination_When{name}_ShouldRefuseWithField");

        const string bucket = BackupSettingsRules.BucketField;
        yield return Case("BucketBlank", bucket, Valid with { Bucket = "  " });
        yield return Case("BucketNull", bucket, Valid with { Bucket = null! });
        yield return Case("BucketUpperCase", bucket, Valid with { Bucket = "Team-Backups" });
        yield return Case("BucketTooShort", bucket, Valid with { Bucket = "ab" });
        yield return Case("BucketTooLong", bucket, Valid with { Bucket = new string('a', 64) });
        yield return Case("BucketEndsWithDot", bucket, Valid with { Bucket = "backups." });
        yield return Case("BucketStartsWithDot", bucket, Valid with { Bucket = ".backups" });
        yield return Case("BucketStartsWithHyphen", bucket, Valid with { Bucket = "-backups" });
        yield return Case("BucketHasTwoDots", bucket, Valid with { Bucket = "team..backups" });
        yield return Case("BucketIsAnIpAddress", bucket, Valid with { Bucket = "192.168.1.10" });
        foreach (var name in new[] { "xn--backups", "sthree-backups", "amzn-s3-demo-backups", "backups-s3alias", "backups--ol-s3", "backups.mrap", "backups--x-s3", "backups--table-s3" })
        {
            yield return Case($"BucketIs_{name}", bucket, Valid with { Bucket = name });
        }

        const string endpoint = BackupSettingsRules.EndpointUrlField;
        yield return Case("EndpointHasNoScheme", endpoint, Valid with { EndpointUrl = "ceph.example.internal/x" });
        yield return Case("EndpointIsFtp", endpoint, Valid with { EndpointUrl = "ftp://ceph.example.internal" });
        yield return Case("EndpointHasUserInfo", endpoint, Valid with { EndpointUrl = "https://admin:hunter2@ceph.example.internal" });
        yield return Case("EndpointHasAnAtSign", endpoint, Valid with { EndpointUrl = "https://ceph.example.internal/a@b" });
        yield return Case("EndpointHasAQuery", endpoint, Valid with { EndpointUrl = Endpoint + "/?token=hunter2" });
        yield return Case("EndpointHasAnEmptyQuery", endpoint, Valid with { EndpointUrl = Endpoint + "/?" });
        yield return Case("EndpointHasAFragment", endpoint, Valid with { EndpointUrl = Endpoint + "/#a" });

        const string region = BackupSettingsRules.RegionField;
        yield return Case("RegionIsNotAnAwsOne", region, Valid with { Region = "us-east-1x" });
        yield return Case("EndpointRegionBlank", region, Valid with { EndpointUrl = Endpoint, Region = "" });
        yield return Case("EndpointRegionHasASpace", region, Valid with { EndpointUrl = Endpoint, Region = "us east 1" });

        yield return Case("EndpointRegionTooLong", region, Valid with { EndpointUrl = Endpoint, Region = new string('r', 65) });

        const string prefix = BackupSettingsRules.PrefixField;
        yield return Case("PrefixStartsWithSlash", prefix, Valid with { Prefix = "/prod" });
        yield return Case("PrefixHasAnEmptyFolder", prefix, Valid with { Prefix = "prod//a" });
        yield return Case("PrefixHasAControlCharacter", prefix, Valid with { Prefix = "pr\u0001od" });
        yield return Case("PrefixTooLong", prefix, Valid with { Prefix = new string('a', 257) });

        const string id = BackupSettingsRules.AccessKeyIdField;
        const string secret = BackupSettingsRules.SecretKeyField;
        yield return Case("AccessKeyIdHasASpace", id, Valid with { AccessKeyId = "AKIA EXAMPLE" });
        yield return Case("AccessKeyIdTooLong", id, Valid with { AccessKeyId = new string('A', 257) });
        yield return Case("SecretClearedButIdKept", id, Valid with { SecretKey = "" });
        yield return Case("SecretHasNoId", id, Valid with { AccessKeyId = " " });
        yield return Case("SecretHasANewline", secret, Valid with { SecretKey = "secret\nkey" });
        yield return Case("SecretTooLong", secret, Valid with { SecretKey = new string('s', 257) });

        yield return Case("BucketAndEndpointWrong", bucket, Valid with { Bucket = "", EndpointUrl = "no" });
        yield return Case("EndpointAndRegionWrong", endpoint, Valid with { EndpointUrl = "no", Region = "" });
        yield return Case("RegionAndPrefixWrong", region, Valid with { Region = "", Prefix = "/" });
        yield return Case("PrefixAndKeysWrong", prefix, Valid with { Prefix = "/", AccessKeyId = "a b" });
    }

    [TestCaseSource(nameof(RefusedS3))]
    public void Destination_WhenS3BreaksARule_ShouldRefuseWithField(S3DestinationConfig s3, string field)
    {
        var result = S3(s3);

        result.Value.ShouldBeNull();
        result.Error.ShouldNotBeNull().Field.ShouldBe(field);
    }

    [Test]
    public void Destination_WhenProviderUnknown_ShouldRefuseWithField()
    {
        var result = BackupSettingsRules.Destination(new BackupDestinationConfig("S3", Valid));

        result.Error.ShouldNotBeNull().Field.ShouldBe(BackupSettingsRules.ProviderField);
    }

    [Test]
    public void Destination_WhenS3Valid_ShouldTrimAndNormalise()
    {
        var sent = new S3DestinationConfig(" us-east-1 ", $" {Endpoint}/ ", " team-backups ", " prod ", true, " AKIAEXAMPLE ", "secret");

        var result = BackupSettingsRules.Destination(
            new BackupDestinationConfig(BackupDestinationConfig.S3Provider, sent, new FolderDestinationConfig("/left/over")));

        result.Error.ShouldBeNull();
        result.Value.ShouldBe(new BackupDestinationConfig(
            BackupDestinationConfig.S3Provider,
            new S3DestinationConfig("us-east-1", Endpoint, "team-backups", "prod/", true, "AKIAEXAMPLE", "secret")));
    }

    [Test]
    public void Destination_WhenEveryFieldIsAsLongAsAllowed_ShouldAccept()
    {
        var result = S3(new S3DestinationConfig(
            new string('r', 62) + "_1", Endpoint, new string('b', 63), new string('p', 255) + "/", false, new string('A', 256), new string('s', 256)));

        result.Error.ShouldBeNull();
    }

    // A blank endpoint or access key ID is none, and the secret stays as sent: the app may still fill in a saved one.
    [TestCase("AKIAEXAMPLE", null)]
    [TestCase(" ", null)]
    [TestCase(null, "")]
    [TestCase(null, null)]
    public void Destination_WhenKeysAreLeftToTheApp_ShouldAccept(string? accessKeyId, string? secretKey)
    {
        var result = S3(Valid with { EndpointUrl = " ", Prefix = "", AccessKeyId = accessKeyId, SecretKey = secretKey });

        result.Error.ShouldBeNull();
        var s3 = result.Value.ShouldNotBeNull().S3.ShouldNotBeNull();
        s3.EndpointUrl.ShouldBeNull();
        s3.Prefix.ShouldBe("");
        s3.SecretKey.ShouldBe(secretKey);
        s3.AccessKeyId.ShouldBe(string.IsNullOrWhiteSpace(accessKeyId) ? null : accessKeyId);
    }

    [TestCase("")]
    [TestCase("  ")]
    [TestCase("backups")]
    [TestCase("./backups")]
    [TestCase("/")]
    [TestCase("//")]
    [TestCase("/.")]
    [TestCase("/srv/../backups")]
    [TestCase("/srv/backups/..")]
    [TestCase("/srv/back\u0000ups")]
    [TestCase("/srv/back\nups")]
    public void Destination_WhenFolderIsRelativeOrRoot_ShouldRefuse(string path)
    {
        var result = Folder(path);

        result.Value.ShouldBeNull();
        result.Error.ShouldNotBeNull().Field.ShouldBe(BackupSettingsRules.FolderPathField);
    }

    [TestCase("/srv/backups", "/srv/backups")]
    [TestCase(" /srv/backups/ ", "/srv/backups")]
    [TestCase("/srv//./backups", "/srv/backups")]
    [TestCase("/srv/backups..old", "/srv/backups..old")]
    public void Destination_WhenFolderValid_ShouldNormalise(string path, string expected)
    {
        var result = Folder(path);

        result.Error.ShouldBeNull();
        result.Value.ShouldBe(new BackupDestinationConfig(
            BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig(expected)));
    }

    [Test]
    public void Cron_WhenValid_ShouldTrim()
    {
        var result = Rules().Cron(" 0 2 * * * ");

        result.ShouldBe(new BackupRuleResult<string>("0 2 * * *", null));
    }

    [TestCase(null, BackupCron.WrongFieldsError)]
    [TestCase("* * * * *", BackupCron.TooOftenError)]
    public void Cron_WhenInvalid_ShouldRefuse(string? cron, string message)
    {
        var result = Rules().Cron(cron);

        result.ShouldBe(new BackupRuleResult<string>(null, new BackupSettingsError(BackupSettingsRules.CronField, message)));
    }

    [TestCase(0, false)]
    [TestCase(1, true)]
    [TestCase(365, true)]
    [TestCase(366, false)]
    public void KeepCount_WhenGiven_ShouldAllowOneToAYear(int keepCount, bool allowed)
    {
        var result = BackupSettingsRules.KeepCount(keepCount);

        (result.Error is null).ShouldBe(allowed);
        result.Error?.Field.ShouldBe(BackupSettingsRules.KeepCountField);
    }

    [TestCase(null, false)]
    [TestCase("elevenchars", false)]
    [TestCase("            ", false)]
    [TestCase("twelve chars", true)]
    [TestCase("  padded passphrase  ", true)]
    public void Passphrase_WhenGiven_ShouldNotTrim(string? passphrase, bool allowed)
    {
        var result = BackupSettingsRules.Passphrase(passphrase);

        result.Value.ShouldBe(allowed ? passphrase : null);
        (result.Error is null).ShouldBe(allowed);
    }

    [TestCase(256, true)]
    [TestCase(257, false)]
    public void Passphrase_WhenLong_ShouldAllowUpTo256(int length, bool allowed)
    {
        var result = BackupSettingsRules.Passphrase(new string('p', length));

        (result.Error is null).ShouldBe(allowed);
    }

    [Test]
    public void Errors_WhenReturned_ShouldNotRepeatTheValue()
    {
        const string marker = "zq9 marker";
        var errors = new[]
        {
            S3(Valid with { Bucket = marker }).Error,
            S3(Valid with { Region = marker }).Error,
            S3(Valid with { EndpointUrl = marker }).Error,
            S3(Valid with { EndpointUrl = $"https://u:{marker}@ceph.example.internal" }).Error,
            S3(Valid with { EndpointUrl = $"{Endpoint}?{marker}" }).Error,
            S3(Valid with { Prefix = "/" + marker }).Error,
            S3(Valid with { AccessKeyId = marker }).Error,
            S3(Valid with { SecretKey = marker }).Error,
            BackupSettingsRules.Destination(new BackupDestinationConfig(marker, Valid)).Error,
            Folder(marker).Error,
            Folder($"/{marker}/..").Error,
            Rules().Cron(marker).Error,
            BackupSettingsRules.Passphrase("zq9 marker").Error,
        };

        errors.ShouldAllBe(error => error != null && !error.Message.Contains("zq9"));
    }

    [Test]
    public void Result_WhenPrinted_ShouldNotShowTheValue()
    {
        BackupSettingsRules.Passphrase("zq9 a passphrase").ToString().ShouldBe("Accepted");
        S3(Valid with { SecretKey = "zq9secret" }).ToString().ShouldBe("Accepted");
        BackupSettingsRules.KeepCount(0).ToString().ShouldContain("keepCount");
    }

    [Test]
    public void Rules_WhenBackupsAdded_ShouldBeRegistered()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));

        RulesRegistration.Add(new BackupsBuilder(services, new BackupsOptions("test", "Test", "TEST_BACKUP_")));

        services.ShouldContain(service => service.ServiceType == typeof(BackupSettingsRules));
    }
}
