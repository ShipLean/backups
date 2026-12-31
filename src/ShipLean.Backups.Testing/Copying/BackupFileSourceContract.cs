using System.Text;
using System.Text.RegularExpressions;

namespace ShipLean.Backups.Testing.Copying;

// Behaviour every IBackupFileSource must have. A subclass supplies the source and the app's own ways to change what it
// reads. A source without versions, or one whose files are never deleted, says so with HasVersions and HasDeletes; its
// tests then check that it gives no versions and names no deleted key.
[TestFixture]
public abstract partial class BackupFileSourceContract
{
    // The same source for the whole of a test, and an empty or separate one for the next: make it in a [SetUp].
    protected abstract IBackupFileSource Source { get; }

    protected virtual bool HasVersions => true;

    protected virtual bool HasDeletes => true;

    // A key no test has used, in the form the app's keys have.
    protected virtual string NewKey() => $"contract/{Guid.NewGuid():N}";

    // Stores a new file the way the app does, reading content to its end asynchronously. One test hands in content that
    // stops half-way, to see that the file is not listed before the write is done.
    protected abstract Task AddAsync(string key, Stream content, string contentType);

    // Only called when HasVersions.
    protected abstract Task ReplaceAsync(string key, Stream content, string contentType);

    // Only called when HasDeletes.
    protected abstract Task DeleteAsync(string key);

    [Test]
    public async Task List_WhenFilesAreAdded_ShouldListEveryKeyOnce()
    {
        string[] keys = [NewKey(), NewKey(), NewKey()];
        foreach (var key in keys)
        {
            await AddAsync(key, Bytes("one"), "text/plain");
        }

        var listed = await ListAsync();

        Source.Rules.Versioned.ShouldBe(HasVersions);
        listed.Select(file => file.Key).Where(keys.Contains).ShouldBe(keys, ignoreOrder: true);
        listed.ShouldAllBe(file => IsRightVersion(file.Version));
    }

    // Replaced often enough that a counter written without leading zeros would sort wrongly.
    [Test]
    public async Task List_WhenAFileIsReplaced_ShouldGiveALaterVersion()
    {
        var key = NewKey();
        await AddAsync(key, Bytes("0"), "text/plain");
        var versions = new List<string?> { await VersionAsync(key) };

        for (var i = 1; HasVersions && i <= 11; i++)
        {
            await ReplaceAsync(key, Bytes($"{i}"), "text/plain");
            versions.Add(await VersionAsync(key));
        }

        versions.ShouldAllBe(version => IsRightVersion(version));
        versions.Zip(versions.Skip(1)).ShouldAllBe(pair => string.CompareOrdinal(pair.First, pair.Second) < 0);
    }

    [Test]
    public async Task Delete_WhenAFileIsDeleted_ShouldNameItAsDeletedAndNotListIt()
    {
        var (kept, deleted) = await AddTwoAndDeleteOneAsync();

        var listed = (await ListAsync()).Select(file => file.Key).ToList();
        var named = await ListDeletedAsync();

        listed.ShouldContain(kept);
        named.ShouldNotContain(kept);
        listed.Contains(deleted).ShouldBe(!HasDeletes);
        named.Contains(deleted).ShouldBe(HasDeletes);
    }

    [Test]
    public async Task ListDeleted_WhenReadAgain_ShouldStillNameTheKey()
    {
        var (_, deleted) = await AddTwoAndDeleteOneAsync();
        var first = await ListDeletedAsync();

        var second = await ListDeletedAsync();

        first.Contains(deleted).ShouldBe(HasDeletes);
        second.Contains(deleted).ShouldBe(HasDeletes);
    }

    [Test]
    public async Task List_WhenAWriteIsUnfinished_ShouldNotListIt()
    {
        var stored = NewKey();
        var unfinished = NewKey();
        await AddAsync(stored, Bytes("one"), "text/plain");
        using var gated = new GatedStream();
        var add = AddAsync(unfinished, gated, "text/plain");
        IReadOnlyList<BackupFile> during;
        try
        {
            await Task.WhenAny(gated.Paused, add);
            during = await ListAsync();
        }
        finally
        {
            gated.Release();
            await add;
        }

        gated.Paused.IsCompleted.ShouldBeTrue("AddAsync finished without reading the content to its end.");
        during.Select(file => file.Key).ShouldContain(stored);
        during.Select(file => file.Key).ShouldNotContain(unfinished);
        (await ListAsync()).Select(file => file.Key).ShouldContain(unfinished);
    }

    [Test]
    public async Task Open_WhenTheKeyIsListed_ShouldGiveItsBytesTypeAndVersion()
    {
        var key = NewKey();
        await AddAsync(key, Bytes("the file"), "image/png");
        var listed = await VersionAsync(key);

        var opened = await OpenAsync(key);

        opened.ShouldBe(("the file", "image/png", listed));
    }

    [Test]
    public async Task Open_WhenReplacedAfterTheListing_ShouldGiveTheNewBytesAndTheirVersion()
    {
        var key = NewKey();
        await AddAsync(key, Bytes("old"), "text/plain");
        var before = await VersionAsync(key);
        var expected = "old";
        var type = "text/plain";
        if (HasVersions)
        {
            (expected, type) = ("new", "image/png");
            await ReplaceAsync(key, Bytes(expected), type);
        }

        var opened = await OpenAsync(key);

        opened.ShouldBe((expected, type, await VersionAsync(key)));
        (opened?.Version != before).ShouldBe(HasVersions);
    }

    [Test]
    public async Task Open_WhenTheKeyIsNotThere_ShouldBeNull()
    {
        var key = NewKey();
        await AddAsync(key + "-longer", Bytes("one"), "text/plain");

        var opened = await Source.OpenAsync(key, CancellationToken.None);

        opened.ShouldBeNull();
    }

    private bool IsRightVersion(string? version) =>
        HasVersions ? version is not null && VersionForm().IsMatch(version) : version is null;

    private async Task<(string Kept, string Deleted)> AddTwoAndDeleteOneAsync()
    {
        var kept = NewKey();
        var deleted = NewKey();
        await AddAsync(kept, Bytes("one"), "text/plain");
        await AddAsync(deleted, Bytes("two"), "text/plain");
        if (HasDeletes)
        {
            await DeleteAsync(deleted);
        }

        return (kept, deleted);
    }

    private async Task<IReadOnlyList<BackupFile>> ListAsync()
    {
        var listed = new List<BackupFile>();
        await foreach (var file in Source.ListAsync(CancellationToken.None))
        {
            listed.Add(file);
        }

        return listed;
    }

    private async Task<IReadOnlyList<string>> ListDeletedAsync()
    {
        var listed = new List<string>();
        await foreach (var key in Source.ListDeletedAsync(CancellationToken.None))
        {
            listed.Add(key);
        }

        return listed;
    }

    private async Task<string?> VersionAsync(string key) => (await ListAsync()).Single(file => file.Key == key).Version;

    private async Task<(string Text, string ContentType, string? Version)?> OpenAsync(string key)
    {
        var file = await Source.OpenAsync(key, CancellationToken.None);
        if (file is null)
        {
            return null;
        }

        await using var content = file.Content;
        using var reader = new StreamReader(content, Encoding.UTF8);
        return (await reader.ReadToEndAsync(), file.ContentType, file.Version);
    }

    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

    [GeneratedRegex(@"^[0-9A-Za-z]{1,32}\z", RegexOptions.None, 1000)]
    private static partial Regex VersionForm();
}
