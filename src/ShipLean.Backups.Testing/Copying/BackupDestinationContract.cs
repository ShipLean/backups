using System.Text;
namespace ShipLean.Backups.Testing.Copying;

// Behaviour every IBackupDestination must have, whatever it writes to. Create may hand every test the same destination
// (one bucket for the class): each test works under its own key root. The tests dispose nothing: the subclass creates
// the destinations, so it disposes what Create and CreateUnreachable return, in a tear-down.
[TestFixture]
public abstract class BackupDestinationContract
{
    protected abstract IBackupDestination Create();

    // A destination every call fails on: in memory, Fail on every step; for a real store, say, keys it refuses (a bucket
    // that doesn't exist won't do for S3, where HEAD on it reads as a missing key).
    protected abstract IBackupDestination CreateUnreachable();

    // IBackupDestination can't read an object back. A subclass that has its own way says so and gives the bytes, and
    // the tests then compare them and not only the size.
    protected virtual bool CanReadBack => false;

    // Only called when CanReadBack.
    protected virtual Task<byte[]> ReadBackAsync(IBackupDestination destination, string key) =>
        throw new NotSupportedException("Override ReadBackAsync when CanReadBack is true.");

    [Test]
    public async Task Put_WhenExistsChecked_ShouldBeTrue()
    {
        var destination = Create();
        var root = Root();

        await destination.PutAsync(root + "a.slbk", Bytes("abc"), CancellationToken.None);

        (await destination.ExistsAsync(root + "a.slbk", CancellationToken.None)).ShouldBeTrue();
        (await destination.ExistsAsync(root + "b.slbk", CancellationToken.None)).ShouldBeFalse();
    }

    [Test]
    public async Task Exists_WhenOnlyALongerKeyExists_ShouldBeFalse()
    {
        var destination = Create();
        var root = Root();

        await destination.PutAsync(root + "a/bc", Bytes("abc"), CancellationToken.None);

        (await destination.ExistsAsync(root + "a/b", CancellationToken.None)).ShouldBeFalse();
    }

    [Test]
    public async Task Delete_WhenExists_ShouldRemove()
    {
        var destination = Create();
        var root = Root();
        await destination.PutAsync(root + "a.slbk", Bytes("abc"), CancellationToken.None);

        await destination.DeleteAsync(root + "a.slbk", CancellationToken.None);

        (await destination.ExistsAsync(root + "a.slbk", CancellationToken.None)).ShouldBeFalse();
        await destination.DeleteAsync(root + "a.slbk", CancellationToken.None);
    }

    [Test]
    public async Task List_WhenPrefixGiven_ShouldReturnOnlyPrefixWithSizes()
    {
        var destination = Create();
        var root = Root();
        await destination.PutAsync(root + "database/one.slbk", Bytes("abc"), CancellationToken.None);
        await destination.PutAsync(root + "database/two.slbk", Bytes("abcde"), CancellationToken.None);
        await destination.PutAsync(root + "attachments/g1/x.slbk", Bytes("a"), CancellationToken.None);

        var listed = await ListAsync(destination, root + "database/");

        listed.OrderBy(o => o.Key, StringComparer.Ordinal).ShouldBe(
            [new BackupObject(root + "database/one.slbk", 3), new BackupObject(root + "database/two.slbk", 5)]);
    }

    [Test]
    public async Task Put_WhenReplacing_ShouldKeepLatest()
    {
        var destination = Create();
        var root = Root();
        await destination.PutAsync(root + "a.slbk", Bytes("one"), CancellationToken.None);

        await destination.PutAsync(root + "a.slbk", Bytes("longer"), CancellationToken.None);

        var listed = await ListAsync(destination, root);

        listed.ShouldBe([new BackupObject(root + "a.slbk", 6)]);
    }

    [Test]
    public async Task Put_WhenContentIsLargeAndBinary_ShouldStoreItAll()
    {
        var destination = Create();
        var key = Root() + "a.slbk";
        var content = new byte[300_000];
        new Random(5).NextBytes(content);
        (content[0], content[1], content[2]) = (0x00, 0xFF, 0xFE);

        await destination.PutAsync(key, new MemoryStream(content), CancellationToken.None);

        (await ListAsync(destination, key)).ShouldBe([new BackupObject(key, content.Length)]);
        var stored = CanReadBack ? await ReadBackAsync(destination, key) : content;
        stored.ShouldBe(content);
    }

    [Test]
    public async Task Probe_WhenWritable_ShouldBeOk()
    {
        var destination = Create();

        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeTrue(result.Message);
        result.Step.ShouldBeNull();
        var keys = (await ListAsync(destination, "")).Select(o => o.Key).ToList();
        keys.ShouldNotContain(key => key.Contains("-probe-", StringComparison.Ordinal));
    }

    [Test]
    public async Task List_WhenKeyHasSeveralFolders_ShouldReturnItWhole()
    {
        var destination = Create();
        var root = Root();
        await destination.PutAsync(root + "versioned/g1/0001/notes/deep/a.slbk", Bytes("abc"), CancellationToken.None);

        var listed = await ListAsync(destination, root);

        listed.ShouldBe([new BackupObject(root + "versioned/g1/0001/notes/deep/a.slbk", 3)]);
    }

    // A prefix is text, as in S3, not a folder.
    [Test]
    public async Task List_WhenPrefixEndsInsideAName_ShouldReturnEveryKeyStartingWithIt()
    {
        var destination = Create();
        var root = Root();
        await destination.PutAsync(root + "a/b", Bytes("a"), CancellationToken.None);
        await destination.PutAsync(root + "a/bc", Bytes("ab"), CancellationToken.None);
        await destination.PutAsync(root + "a/x", Bytes("abc"), CancellationToken.None);

        var listed = await ListAsync(destination, root + "a/b");

        listed.Select(o => o.Key).ShouldBe([root + "a/b", root + "a/bc"], ignoreOrder: true);
    }

    [TestCase("put")]
    [TestCase("exists")]
    [TestCase("delete")]
    [TestCase("list")]
    [TestCase("probe")]
    public async Task Call_WhenCancelled_ShouldThrowOperationCanceled(string call)
    {
        var destination = Create();
        var root = Root();
        await destination.PutAsync(root + "a.slbk", Bytes("abc"), CancellationToken.None);
        var cancelled = new CancellationToken(canceled: true);

        await Should.ThrowAsync<OperationCanceledException>(() => CallAsync(destination, call, root, cancelled));
    }

    [Test]
    public async Task Probe_WhenNothingWorks_ShouldReturnAResultAndNotThrow()
    {
        var destination = CreateUnreachable();

        // A throw fails the test: the failure has to come back as the result.
        var result = await destination.ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeFalse();
    }

    [Test]
    public async Task Probe_WhenWriteFails_ShouldReportWriteStep()
    {
        var result = await CreateUnreachable().ProbeAsync(CancellationToken.None);

        result.Ok.ShouldBeFalse();
        result.Step.ShouldBe(BackupProbeResult.WriteStep);
        result.Message.ShouldNotBeNullOrWhiteSpace();
    }

    // Callers catch BackupDestinationException and nothing else, so no store's own exception may get out.
    [Test]
    public async Task Put_WhenUnwritable_ShouldThrowDestinationException()
    {
        await Should.ThrowAsync<BackupDestinationException>(
            () => CreateUnreachable().PutAsync(Root() + "a.slbk", Bytes("abc"), CancellationToken.None));
    }

    [Test]
    public async Task Exists_WhenUnreadable_ShouldThrowDestinationException()
    {
        await Should.ThrowAsync<BackupDestinationException>(() => CreateUnreachable().ExistsAsync(Root() + "a.slbk", CancellationToken.None));
    }

    [Test]
    public async Task List_WhenUnreadable_ShouldThrowDestinationException()
    {
        await Should.ThrowAsync<BackupDestinationException>(() => ListAsync(CreateUnreachable(), Root()));
    }

    [Test]
    public async Task Delete_WhenUndeletable_ShouldThrowDestinationException()
    {
        await Should.ThrowAsync<BackupDestinationException>(() => CreateUnreachable().DeleteAsync(Root() + "a.slbk", CancellationToken.None));
    }

    private static Task CallAsync(IBackupDestination destination, string call, string root, CancellationToken cancellationToken) => call switch
    {
        "put" => destination.PutAsync(root + "b.slbk", Bytes("abc"), cancellationToken),
        "exists" => destination.ExistsAsync(root + "a.slbk", cancellationToken),
        "delete" => destination.DeleteAsync(root + "a.slbk", cancellationToken),
        "list" => ListAsync(destination, root, cancellationToken),
        "probe" => destination.ProbeAsync(cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, "Unknown call."),
    };

    private static async Task<IReadOnlyList<BackupObject>> ListAsync(
        IBackupDestination destination, string prefix, CancellationToken cancellationToken = default)
    {
        var listed = new List<BackupObject>();
        await foreach (var item in destination.ListAsync(prefix, cancellationToken))
        {
            listed.Add(item);
        }

        return listed;
    }

    private static string Root() => $"contract/{Guid.NewGuid():N}/";

    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));
}
