using System.Net;
using System.Net.Sockets;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using ShipLean.Backups.Destinations.S3;
using ShipLean.Backups.Tests.Support;

namespace ShipLean.Backups.Tests.Destinations.S3;

[TestFixture]
public class S3BackupDestinationTests
{
    private const int ObjectCount = 1005;
    private const long PartSize = S3BackupDestination.MinimumMultipartThreshold;
    private static readonly BackupsOptions Options = new("my-app", "My App", "MYAPP_BACKUP_");

    [Test]
    public async Task List_WhenOverThousandObjects_ShouldPage()
    {
        var config = await TestServers.NewBucketAsync();
        await using var destination = new S3BackupDestination(config, Options);
        await Parallel.ForEachAsync(
            Enumerable.Range(0, ObjectCount),
            new ParallelOptions { MaxDegreeOfParallelism = 8 },
            async (index, token) => await destination.PutAsync($"many/{index:D5}.slbk", new MemoryStream([1, 2]), token));

        var listed = new List<BackupObject>();
        await foreach (var item in destination.ListAsync("many/", CancellationToken.None))
        {
            listed.Add(item);
        }

        listed.Count.ShouldBe(ObjectCount);
        listed.Select(o => o.Key).Distinct().Count().ShouldBe(ObjectCount);
        listed.ShouldAllBe(o => o.Size == 2);
    }

    [Test]
    public async Task Probe_WhenBucketMissing_ShouldFailAtWrite()
    {
        var config = await TestServers.NewBucketAsync();
        await using var destination = new S3BackupDestination(config with { Bucket = config.Bucket + "-gone" }, Options);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeFalse();
        result.Step.ShouldBe(BackupProbeResult.WriteStep);
        result.Message.ShouldContain(config.Bucket + "-gone");
    }

    [Test]
    public async Task Probe_WhenCredentialsWrong_ShouldFailWithoutSecret()
    {
        const string wrongSecret = "wrong-secret-key-value";
        var config = await TestServers.NewBucketAsync();
        await using var destination = new S3BackupDestination(config with { SecretKey = wrongSecret }, Options);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeFalse();
        result.Step.ShouldBe(BackupProbeResult.WriteStep);
        result.Message.ShouldNotContain(wrongSecret);
        result.Message.ShouldNotContain(config.SecretKey!);
    }

    [Test]
    public async Task Put_WhenCredentialsWrong_ShouldNameBucketWithoutSecret()
    {
        const string wrongSecret = "wrong-secret-key-value";
        var config = await TestServers.NewBucketAsync();
        await using var destination = new S3BackupDestination(config with { SecretKey = wrongSecret }, Options);

        var thrown = await Should.ThrowAsync<BackupDestinationException>(
            () => destination.PutAsync("a.slbk", new MemoryStream([1]), CancellationToken.None));

        thrown.Message.ShouldContain(config.Bucket);
        thrown.Message.ShouldNotContain(wrongSecret);
        thrown.Message.ShouldNotContain(config.SecretKey!);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Create_WhenEndpoint_ShouldUsePathStyleSetting(bool forcePathStyle)
    {
        var config = new S3DestinationConfig("eu-west-1", "https://s3.example.test", "b", "", forcePathStyle, "id", "secret");

        var settings = S3ClientSettings.From(config);

        settings.Config.ForcePathStyle.ShouldBe(forcePathStyle);
        new Uri(settings.Config.ServiceURL).ShouldBe(new Uri("https://s3.example.test"));
        settings.Config.AuthenticationRegion.ShouldBe("eu-west-1");
        settings.Credentials.ShouldNotBeNull();
        // Some S3-compatible services refuse the SDK's default checksums.
        settings.Config.RequestChecksumCalculation.ShouldBe(RequestChecksumCalculation.WHEN_REQUIRED);
        settings.Config.ResponseChecksumValidation.ShouldBe(ResponseChecksumValidation.WHEN_REQUIRED);
    }

    [Test]
    public void Create_WhenNoKeys_ShouldUseDefaultChain()
    {
        var config = new S3DestinationConfig("eu-west-1", null, "b", "", false, null, null);

        var settings = S3ClientSettings.From(config);

        settings.Credentials.ShouldBeNull();
        settings.Config.RegionEndpoint.SystemName.ShouldBe("eu-west-1");
        settings.Config.ServiceURL.ShouldBeNull();
    }

    [Test]
    public async Task Put_WhenLarge_ShouldUseMultipart()
    {
        var config = await TestServers.NewBucketAsync();
        await using var destination = new S3BackupDestination(config, Options, PartSize);
        var content = new byte[(int)(PartSize * 2) + 1000];
        Random.Shared.NextBytes(content);

        await destination.PutAsync("big.slbk", new MemoryStream(content), CancellationToken.None);

        using var client = TestServers.CreateClient(config);
        var metadata = await client.GetObjectMetadataAsync(config.Bucket, "big.slbk");
        metadata.ETag.ShouldContain("-3");
        using var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = config.Bucket, Key = "big.slbk" });
        using var read = new MemoryStream();
        await response.ResponseStream.CopyToAsync(read);
        read.ToArray().ShouldBe(content);
    }

    [Test]
    public async Task Put_WhenSmall_ShouldNotUseMultipart()
    {
        var config = await TestServers.NewBucketAsync();
        await using var destination = new S3BackupDestination(config, Options, PartSize);

        await destination.PutAsync("small.slbk", new MemoryStream([1, 2, 3]), CancellationToken.None);

        using var client = TestServers.CreateClient(config);
        (await client.GetObjectMetadataAsync(config.Bucket, "small.slbk")).ETag.ShouldNotContain("-");
    }

    [Test]
    public void Create_WhenOnlyAccessKey_ShouldThrow()
    {
        var config = new S3DestinationConfig("eu-west-1", null, "b", "", false, "id", null);

        var thrown = Should.Throw<BackupDestinationException>(() => S3ClientSettings.From(config));

        thrown.Message.ShouldBe("The s3 backup destination needs both an access key id and a secret key, or neither.");
    }

    [Test]
    public void Create_WhenOnlySecretKeyEmptyId_ShouldThrow()
    {
        var config = new S3DestinationConfig("eu-west-1", null, "b", "", false, "", "secret");

        Should.Throw<BackupDestinationException>(() => S3ClientSettings.From(config));
    }

    [Test]
    public void Create_WhenEndpointEmpty_ShouldUseAws()
    {
        var config = new S3DestinationConfig("eu-west-1", "", "b", "", false, null, null);

        var settings = S3ClientSettings.From(config);

        settings.Config.ServiceURL.ShouldBeNull();
        settings.Config.RegionEndpoint.SystemName.ShouldBe("eu-west-1");
    }

    [Test]
    public void ToString_WhenCredentials_ShouldLeaveThemOut()
    {
        var config = new S3DestinationConfig("eu-west-1", "https://s3.example.test", "b", "", true, "the-key-id", "the-secret-value");

        var text = S3ClientSettings.From(config).ToString();

        text.ShouldNotContain("the-key-id");
        text.ShouldNotContain("the-secret-value");
    }

    [Test]
    public async Task Exists_WhenBucketMissing_ShouldThrow()
    {
        var config = await TestServers.NewBucketAsync();
        await using var destination = new S3BackupDestination(config with { Bucket = config.Bucket + "-gone" }, Options);

        var thrown = await Should.ThrowAsync<BackupDestinationException>(() => destination.ExistsAsync("a.slbk", CancellationToken.None));

        thrown.Message.ShouldContain(config.Bucket + "-gone");
    }

    [Test]
    public async Task Put_WhenEndpointTimesOut_ShouldThrowDestinationException()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var config = new S3DestinationConfig(
            "us-east-1", $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", "b", "", true, "id", "secret");
        var settings = S3ClientSettings.From(config);
        settings.Config.Timeout = TimeSpan.FromMilliseconds(300);
        settings.Config.MaxErrorRetry = 0;
        await using var destination = new S3BackupDestination(config, settings, Options);

        var thrown = await Should.ThrowAsync<BackupDestinationException>(
            () => destination.PutAsync("a.slbk", new MemoryStream([1]), CancellationToken.None));

        thrown.Message.ShouldContain("'b'");
    }

    [Test]
    public async Task Probe_WhenEndpointTimesOut_ShouldReturnFailedStep()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var config = new S3DestinationConfig(
            "us-east-1", $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", "b", "", true, "id", "secret");
        var settings = S3ClientSettings.From(config);
        settings.Config.Timeout = TimeSpan.FromMilliseconds(300);
        settings.Config.MaxErrorRetry = 0;
        await using var destination = new S3BackupDestination(config, settings, Options);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeFalse();
        result.Step.ShouldBe(BackupProbeResult.WriteStep);
    }

    [TestCase("not a url:the-password@", "eu-west-1")]
    [TestCase(null, "the-password/x")]
    [TestCase("ftp://the-password@s3.example.test", "eu-west-1")]
    [TestCase("the-password.example.test:9000", "eu-west-1")]
    public void Create_WhenEndpointOrRegionInvalid_ShouldThrowWithoutRepeatingIt(string? endpointUrl, string region)
    {
        var config = new S3DestinationConfig(region, endpointUrl, "b", "", false, "id", "secret");

        var thrown = Should.Throw<BackupDestinationException>(() => new S3BackupDestination(config, Options));

        thrown.ToString().ShouldNotContain("the-password");
        thrown.Message.ShouldBe("The s3 backup destination's endpoint URL or region is not valid.");
    }

    [Test]
    public async Task Probe_WhenProductSet_ShouldNameTheObjectAfterIt()
    {
        var config = await TestServers.NewBucketAsync("nightly/");
        using var client = TestServers.CreateClient(config);
        // The probe deletes what it wrote; a versioned bucket still shows the name.
        await client.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = config.Bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
        });
        await using var destination = new S3BackupDestination(config, Options);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeTrue(result.Message);
        var versions = await client.ListVersionsAsync(new ListVersionsRequest { BucketName = config.Bucket });
        versions.Versions.Select(v => v.Key).Distinct().ShouldHaveSingleItem().ShouldStartWith("nightly/.my-app-probe-");
    }

    // The server's own error text holds both keys and a signed URL, in the message and in the error code.
    [TestCase("AccessDenied", "AccessDenied, HTTP 403")]
    [TestCase("AccessDenied\n", "error, HTTP 403")]
    [TestCase(ScriptedS3Server.SecretKey, "error, HTTP 403")]
    [TestCase(ScriptedS3Server.AccessKeyId, "error, HTTP 403")]
    [TestCase("https://s3.example.test/b?X-Amz-Signature=abc123", "error, HTTP 403")]
    public async Task Messages_WhenACallFails_ShouldHoldNoSecret(string errorCode, string detail)
    {
        using var server = ScriptedS3Server.Refusing(errorCode);
        var config = server.Config;
        // The server does send them: the SDK's own exception shows it.
        using var client = TestServers.CreateClient(config);
        var raw = await Should.ThrowAsync<AmazonS3Exception>(() => client.DeleteObjectAsync(config.Bucket, "a"));
        raw.ToString().ShouldContain(ScriptedS3Server.SecretKey);
        await using var destination = new S3BackupDestination(config, Options, PartSize);

        var thrown = new List<BackupDestinationException>
        {
            await Should.ThrowAsync<BackupDestinationException>(
                () => destination.PutAsync("a.slbk", new MemoryStream([1]), CancellationToken.None)),
            await Should.ThrowAsync<BackupDestinationException>(
                () => destination.PutAsync("big.slbk", new MemoryStream(new byte[PartSize + 1]), CancellationToken.None)),
            await Should.ThrowAsync<BackupDestinationException>(() => destination.ExistsAsync("a.slbk", CancellationToken.None)),
            await Should.ThrowAsync<BackupDestinationException>(() => destination.DeleteAsync("a.slbk", CancellationToken.None)),
            await Should.ThrowAsync<BackupDestinationException>(async () =>
            {
                await foreach (var item in destination.ListAsync("", CancellationToken.None))
                {
                    Assert.Fail($"The server refuses, yet listed {item.Key}.");
                }
            }),
        };
        var probe = await destination.ProbeAsync(CancellationToken.None);

        // ToString is what a log shows: the message and every inner exception.
        var texts = thrown.Select(e => e.ToString()).Append(probe.Message).ToList();
        texts.ShouldAllBe(text => !text.Contains(ScriptedS3Server.SecretKey, StringComparison.Ordinal));
        texts.ShouldAllBe(text => !text.Contains(ScriptedS3Server.AccessKeyId, StringComparison.Ordinal));
        texts.ShouldAllBe(text => !text.Contains("X-Amz-", StringComparison.Ordinal));
        probe.Message.ShouldBe($"S3 write on bucket 'scripted' failed ({detail}).");
    }
}
