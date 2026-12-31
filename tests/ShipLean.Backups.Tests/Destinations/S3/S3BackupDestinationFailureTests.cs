using System.Diagnostics;
using System.Net;
using Amazon.Runtime;
using ShipLean.Backups.Destinations.S3;
using Server = ShipLean.Backups.Tests.Destinations.S3.ScriptedS3Server;

namespace ShipLean.Backups.Tests.Destinations.S3;

// What the destination does when a call goes wrong, against a server that fails on demand.
[TestFixture]
public class S3BackupDestinationFailureTests
{
    private const long PartSize = S3BackupDestination.MinimumMultipartThreshold;
    private static readonly BackupsOptions Options = new("my-app", "My App", "MYAPP_BACKUP_");

    // Well over the destination's own limit on a tidy-up call, and well under the client's timeout.
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    [TestCase("answers")]
    [TestCase("refuses")]
    [TestCase("stalls")]
    public async Task Put_WhenAPartIsRefused_ShouldAbortAndReportThePart(string abort)
    {
        using var server = new Server(request => Multipart(request, abort, Server.Error(HttpStatusCode.Forbidden, "PartRefused")));
        await using var destination = Destination(server);
        var watch = Stopwatch.StartNew();

        var thrown = await Should.ThrowAsync<BackupDestinationException>(
            () => destination.PutAsync("big", new MemoryStream(new byte[PartSize + 1]), CancellationToken.None));

        thrown.Message.ShouldBe("S3 write on bucket 'scripted' failed (PartRefused, HTTP 403).");
        server.Requests.ShouldContain(r => r.Method == "DELETE" && r.Url.Contains("uploadId=upload-1"));
        watch.Elapsed.ShouldBeLessThan(Soon);
    }

    [TestCase("answers")]
    [TestCase("refuses")]
    [TestCase("stalls")]
    public async Task Put_WhenCancelledDuringAPart_ShouldAbortAndThrowOperationCanceled(string abort)
    {
        using var cancel = new CancellationTokenSource();
        using var server = new Server(request =>
        {
            if (request.Url.Contains("partNumber="))
            {
                cancel.CancelAfter(TimeSpan.Zero);
            }

            return Multipart(request, abort, Server.Stall());
        });
        // A client that gives up on the stalled abort by itself, with a TimeoutException, before the tidy-up limit does.
        var settings = S3ClientSettings.From(server.Config);
        settings.Config.Timeout = TimeSpan.FromSeconds(2);
        settings.Config.MaxErrorRetry = 0;
        await using var destination = new S3BackupDestination(server.Config, settings, Options, PartSize);
        var watch = Stopwatch.StartNew();

        await Should.ThrowAsync<OperationCanceledException>(
            () => destination.PutAsync("big", new MemoryStream(new byte[PartSize + 1]), cancel.Token));

        server.Requests.ShouldContain(r => r.Method == "DELETE" && r.Url.Contains("uploadId=upload-1"));
        watch.Elapsed.ShouldBeLessThan(Soon);
    }

    [Test]
    public async Task Probe_WhenReadRefused_ShouldFailAtReadAndRemoveTheObject()
    {
        using var server = new Server(r => r.Method == "GET" ? Server.Error(HttpStatusCode.Forbidden, "NoRead") : Server.Ok());
        await using var destination = Destination(server);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeFalse();
        result.Step.ShouldBe(BackupProbeResult.ReadStep);
        result.Message.ShouldContain("NoRead, HTTP 403");
        ShouldHaveRemovedWhatItWrote(server);
    }

    [Test]
    public async Task Probe_WhenBytesDiffer_ShouldFailAtReadAndRemoveTheObject()
    {
        using var server = new Server(r => r.Method == "GET" ? Server.Ok("something else") : Server.Ok());
        await using var destination = Destination(server);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Step.ShouldBe(BackupProbeResult.ReadStep);
        result.Message.ShouldContain("different bytes");
        ShouldHaveRemovedWhatItWrote(server);
    }

    [Test]
    public async Task Probe_WhenDeleteRefused_ShouldFailAtDelete()
    {
        var written = "";
        using var server = new Server(r =>
        {
            if (r.Method == "PUT")
            {
                // The probe writes its own key as the content.
                written = r.Url.Split('?')[0][$"/{Server.Bucket}/".Length..];
            }

            return r.Method switch
            {
                "GET" => Server.Ok(written),
                "DELETE" => Server.Error(HttpStatusCode.Forbidden, "NoDelete"),
                _ => Server.Ok(),
            };
        });
        await using var destination = Destination(server);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeFalse();
        result.Step.ShouldBe(BackupProbeResult.DeleteStep);
        result.Message.ShouldContain("NoDelete, HTTP 403");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Probe_WhenCancelledDuringRead_ShouldRemoveTheObject(bool deleteStalls)
    {
        using var cancel = new CancellationTokenSource();
        using var server = new Server(r =>
        {
            if (r.Method == "GET")
            {
                cancel.CancelAfter(TimeSpan.Zero);
                return Server.Stall();
            }

            return r.Method == "DELETE" && deleteStalls ? Server.Stall() : Server.Ok();
        });
        await using var destination = Destination(server);
        var watch = Stopwatch.StartNew();

        await Should.ThrowAsync<OperationCanceledException>(() => destination.ProbeAsync(cancel.Token));

        ShouldHaveRemovedWhatItWrote(server);
        watch.Elapsed.ShouldBeLessThan(Soon);
    }

    [Test]
    public async Task Probe_WhenWriteTimesOut_ShouldRemoveTheObject()
    {
        using var server = new Server(r => r.Method == "PUT" ? Server.Stall() : Server.Ok());
        var settings = S3ClientSettings.From(server.Config);
        settings.Config.Timeout = TimeSpan.FromSeconds(1);
        settings.Config.MaxErrorRetry = 0;
        await using var destination = new S3BackupDestination(server.Config, settings, Options);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Step.ShouldBe(BackupProbeResult.WriteStep);
        ShouldHaveRemovedWhatItWrote(server);
    }

    [Test]
    public async Task Exists_WhenKeyThere_ShouldAskOnce()
    {
        using var server = new Server(_ => Server.Ok());
        await using var destination = Destination(server);

        var exists = await destination.ExistsAsync("a", CancellationToken.None);

        exists.ShouldBeTrue();
        server.Requests.ShouldHaveSingleItem().Method.ShouldBe("HEAD");
    }

    [Test]
    public async Task Exists_WhenKeyMissingAndBucketThere_ShouldBeFalse()
    {
        using var server = new Server(r => IsKey(r) ? Server.Error(HttpStatusCode.NotFound, "NoSuchKey") : Server.Ok());
        await using var destination = Destination(server);

        var exists = await destination.ExistsAsync("a", CancellationToken.None);

        exists.ShouldBeFalse();
        server.Requests.Select(r => r.Method).ShouldBe(["HEAD", "HEAD"]);
    }

    // A key limited to a prefix may not ask about the bucket.
    [Test]
    public async Task Exists_WhenKeyMissingAndBucketRefusesToAnswer_ShouldBeFalse()
    {
        using var server = new Server(r => Server.Error(IsKey(r) ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden, "Scripted"));
        await using var destination = Destination(server);

        var exists = await destination.ExistsAsync("a", CancellationToken.None);

        exists.ShouldBeFalse();
    }

    [Test]
    public async Task Exists_WhenTheKeyItselfIsRefused_ShouldThrow()
    {
        using var server = new Server(_ => Server.Error(HttpStatusCode.Forbidden, "Scripted"));
        await using var destination = Destination(server);

        var thrown = await Should.ThrowAsync<BackupDestinationException>(() => destination.ExistsAsync("a", CancellationToken.None));

        thrown.Message.ShouldContain("403");
    }

    [TestCase(HttpStatusCode.NotFound, "S3 read failed: the bucket 'scripted' does not exist.")]
    [TestCase(HttpStatusCode.MovedPermanently, "301")]
    [TestCase(HttpStatusCode.NotImplemented, "501")]
    public async Task Exists_WhenKeyMissingAndBucketNotConfirmed_ShouldThrow(HttpStatusCode bucketAnswer, string expected)
    {
        using var server = new Server(r => Server.Error(IsKey(r) ? HttpStatusCode.NotFound : bucketAnswer, "Scripted"));
        await using var destination = Destination(server);

        var thrown = await Should.ThrowAsync<BackupDestinationException>(() => destination.ExistsAsync("a", CancellationToken.None));

        thrown.Message.ShouldContain(expected);
    }

    [Test]
    public async Task List_WhenTruncatedWithoutAToken_ShouldThrow()
    {
        using var server = new Server(_ => Server.Ok(
            "<ListBucketResult><IsTruncated>true</IsTruncated><Contents><Key>a</Key><Size>1</Size></Contents></ListBucketResult>"));
        await using var destination = Destination(server);
        var listed = new List<BackupObject>();

        var thrown = await Should.ThrowAsync<BackupDestinationException>(async () =>
        {
            await foreach (var item in destination.ListAsync("", CancellationToken.None))
            {
                listed.Add(item);
            }
        });

        thrown.Message.ShouldContain("continuation token");
    }

    [TestCase("http://127.0.0.1:1", "(HttpRequestException, ConnectionError, ConnectionRefused)")]
    [TestCase("http://no-such-host.invalid", "(HttpRequestException, NameResolutionError, ")]
    [TestCase("https", "(HttpRequestException, SecureConnectionError")]
    public async Task Probe_WhenConnectionFails_ShouldNameTheCause(string endpoint, string expected)
    {
        using var server = new Server(_ => Server.Ok());
        // "https" asks a plain server for TLS.
        var url = endpoint == "https" ? server.Config.EndpointUrl!.Replace("http:", "https:") : endpoint;
        var config = server.Config with { EndpointUrl = url };
        var settings = S3ClientSettings.From(config);
        settings.Config.MaxErrorRetry = 0;
        await using var destination = new S3BackupDestination(config, settings, Options);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Message.ShouldContain(expected);
    }

    [TestCase(null, "(AmazonClientException: no access key is set, so check that AWS credentials are available)")]
    [TestCase("id", "(AmazonClientException: check the endpoint URL and the credentials)")]
    public async Task Probe_WhenTheClientCannotSign_ShouldSayWhatToCheck(string? accessKeyId, string expected)
    {
        using var server = new Server(_ => Server.Ok());
        var config = server.Config with { AccessKeyId = accessKeyId };
        // Stands in for an empty default chain, which depends on the machine the test runs on.
        var settings = new S3ClientSettings(S3ClientSettings.From(server.Config).Config, new NoCredentials());
        await using var destination = new S3BackupDestination(config, settings, Options);

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Message.ShouldBe($"S3 write on bucket 'scripted' failed {expected}.");
    }

    [TestCase("http://user:the-password@s3.example.test:9000/base?token=the-password", "http://s3.example.test:9000/base")]
    [TestCase("https://the-password@s3.example.test", "https://s3.example.test/")]
    [TestCase("https://s3.example.test/#the-password", "https://s3.example.test/")]
    [TestCase("http://user:12/the-password@s3.example.test", "(not an http URL)")]
    [TestCase("http://user:12#the-password@s3.example.test", "(not an http URL)")]
    [TestCase("user:the-password@s3.example.test", "(not an http URL)")]
    [TestCase("not a url the-password", "(not an http URL)")]
    public void ToString_WhenEndpointHoldsAPassword_ShouldLeaveItOut(string url, string printed)
    {
        var config = new S3DestinationConfig("eu-west-1", url, "b", "", true, "the-key-id", "the-secret");

        var text = config.ToString();

        text.ShouldContain($"EndpointUrl = {printed},");
        text.ShouldContain("AccessKeyId = the-key-id");
        text.ShouldNotContain("the-password");
    }

    [Test]
    public void ClientSettingsToString_WhenEndpointHoldsAPassword_ShouldLeaveItOut()
    {
        var config = new S3DestinationConfig(
            "eu-west-1", "http://user:the-password@s3.example.test:9000/?token=the-password", "b", "", true, "id", "secret");

        var text = S3ClientSettings.From(config).ToString();

        text.ShouldContain("ServiceURL = http://s3.example.test:9000/,");
        text.ShouldNotContain("the-password");
    }

    private static bool IsKey(Server.Request request) => request.Url.Split('?')[0].TrimEnd('/') != $"/{Server.Bucket}";

    private static Server.Reply Multipart(Server.Request request, string abort, Server.Reply part) => request.Method switch
    {
        "POST" => Server.Ok("<InitiateMultipartUploadResult><UploadId>upload-1</UploadId></InitiateMultipartUploadResult>"),
        "PUT" => part,
        _ when abort == "refuses" => Server.Error(HttpStatusCode.Forbidden, "NoAbort"),
        _ when abort == "stalls" => Server.Stall(),
        _ => Server.Ok(),
    };

    private static S3BackupDestination Destination(Server server) => new(server.Config, Options, PartSize);

    private static void ShouldHaveRemovedWhatItWrote(Server server)
    {
        var written = server.Requests.First(r => r.Method == "PUT").Url.Split('?')[0];
        server.Requests.ShouldContain(r => r.Method == "DELETE" && r.Url.Split('?')[0] == written);
    }

    private sealed class NoCredentials : AWSCredentials
    {
        public override ImmutableCredentials GetCredentials() => throw new AmazonClientException("None found.");
    }
}
