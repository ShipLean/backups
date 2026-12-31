using System.Text;
using System.Text.RegularExpressions;

namespace ShipLean.Backups.Testing.Copying;

// Behaviour every IBackupFileSource must have. A subclass supplies the source and the app's own ways to change what it
// reads. A source without versions, or one whose files are never deleted, says so with HasVersions and HasDeletes; the
// tests then check that it gives no versions and names no deleted key, and those of a case it doesn't have are reported
// as ignored, with the reason. An app whose keys or content types are narrower
// than the ones used here overrides NewKey, LongerKey, ContentType and OtherContentType.
[TestFixture]
public abstract partial class BackupFileSourceContract
{
    // The same source for the whole of a test, and an empty or separate one for the next: make it in a [SetUp].
    protected abstract IBackupFileSource Source { get; }

    protected virtual bool HasVersions => true;

    protected virtual bool HasDeletes => true;

    // Versioned sources only: false when the app never stores a file under a key it has deleted.
    protected virtual bool ReusesDeletedKeys => true;

    // Two content types the app can store. An app with only one kind of file returns it for both.
    protected virtual string ContentType => "text/plain";

    protected virtual string OtherContentType => "image/png";

    // A key no test has used, in the form the app's keys have.
    protected virtual string NewKey() => $"contract/{Guid.NewGuid():N}";

    // A key that starts with key and goes on, to see that the two are not mixed up. Null when the app's keys can't do
    // that, as with keys of a fixed length.
    protected virtual string? LongerKey(string key) => key + "-longer";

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
            await AddAsync(key, Bytes("one"), ContentType);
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
        IgnoreWithoutVersions();
        var key = NewKey();
        await AddAsync(key, Bytes("0"), ContentType);
        var versions = new List<string?> { await VersionAsync(key) };

        for (var i = 1; i <= 11; i++)
        {
            await ReplaceAsync(key, Bytes($"{i}"), ContentType);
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
        if (!HasDeletes)
        {
            Assert.Ignore("HasDeletes is false: no file of this source is deleted.");
        }

        var (_, deleted) = await AddTwoAndDeleteOneAsync();
        var first = await ListDeletedAsync();

        var second = await ListDeletedAsync();

        first.ShouldContain(deleted);
        second.ShouldContain(deleted);
    }

    [Test]
    public async Task List_WhenAWriteIsUnfinished_ShouldNotListIt()
    {
        var stored = NewKey();
        var unfinished = NewKey();
        await AddAsync(stored, Bytes("one"), ContentType);
        var before = await ListKeysAsync();
        using var gated = new GatedStream();
        var add = AddAsync(unfinished, gated, ContentType);
        IReadOnlyList<string> during;
        try
        {
            await Task.WhenAny(gated.Paused, add);
            during = await ListKeysAsync();
        }
        finally
        {
            gated.Release();
            await add;
        }

        gated.Paused.IsCompleted.ShouldBeTrue("AddAsync finished without reading the content to its end.");
        before.ShouldContain(stored);
        during.ShouldBe(before, ignoreOrder: true);
        (await ListKeysAsync()).ShouldBe([.. before, unfinished], ignoreOrder: true);
    }

    [Test]
    public async Task Open_WhenTheKeyIsListed_ShouldGiveItsBytesTypeAndVersion()
    {
        var key = NewKey();
        var content = Binary(1);
        await AddAsync(key, new MemoryStream(content), OtherContentType);
        var listed = await VersionAsync(key);

        var opened = await OpenAsync(key);

        opened.Content.ShouldBe(content);
        (opened.ContentType, opened.Version).ShouldBe((OtherContentType, listed));
    }

    [Test]
    public async Task Open_WhenReplacedAfterTheListing_ShouldGiveTheNewBytesAndTheirVersion()
    {
        IgnoreWithoutVersions();
        var key = NewKey();
        await AddAsync(key, new MemoryStream(Binary(2)), ContentType);
        var before = await VersionAsync(key);
        var expected = Binary(3);
        await ReplaceAsync(key, new MemoryStream(expected), OtherContentType);

        var opened = await OpenAsync(key);

        opened.Content.ShouldBe(expected);
        (opened.ContentType, opened.Version).ShouldBe((OtherContentType, await VersionAsync(key)));
        opened.Version.ShouldNotBe(before);
    }

    // The bucket may still hold the old version: a new file under the same or an earlier one would never be copied.
    // Replaced once before the delete, so a count that starts again for a new file is seen.
    [Test]
    public async Task List_WhenADeletedKeyComesBack_ShouldGiveALaterVersion()
    {
        IgnoreWithoutVersions();
        if (!HasDeletes || !ReusesDeletedKeys)
        {
            Assert.Ignore("HasDeletes or ReusesDeletedKeys is false: no deleted key of this source comes back.");
        }

        var key = NewKey();
        await AddAsync(key, Bytes("first"), ContentType);
        await ReplaceAsync(key, Bytes("second"), ContentType);
        var old = await VersionAsync(key);
        await DeleteAsync(key);
        await AddAsync(key, Bytes("third"), ContentType);

        var version = await VersionAsync(key);

        IsRightVersion(version).ShouldBeTrue();
        string.CompareOrdinal(old, version).ShouldBeLessThan(0);
    }

    // As in a run: each file is opened before the next one is listed.
    [Test]
    public async Task Open_WhenTheListIsStillBeingRead_ShouldGiveEveryFile()
    {
        string[] keys = [NewKey(), NewKey(), NewKey()];
        foreach (var key in keys)
        {
            await AddAsync(key, Bytes(key), ContentType);
        }

        var opened = new Dictionary<string, string>();
        await foreach (var file in Source.ListAsync(CancellationToken.None))
        {
            var content = await Source.OpenAsync(file.Key, CancellationToken.None);
            content.ShouldNotBeNull();
            await using var stream = content.Content;
            using var reader = new StreamReader(stream);
            opened[file.Key] = await reader.ReadToEndAsync();
        }

        foreach (var key in keys)
        {
            opened.ShouldContainKeyAndValue(key, key);
        }
    }

    [Test]
    public async Task Open_WhenTheKeyIsNotThere_ShouldBeNull()
    {
        await AddAsync(NewKey(), Bytes("one"), ContentType);

        var opened = await Source.OpenAsync(NewKey(), CancellationToken.None);

        opened.ShouldBeNull();
    }

    [Test]
    public async Task Open_WhenOnlyALongerKeyIsThere_ShouldBeNull()
    {
        var key = NewKey();
        var longer = LongerKey(key);
        if (longer is null)
        {
            Assert.Ignore("LongerKey is null: no key of this app starts with another.");
        }

        await AddAsync(longer, Bytes("one"), ContentType);

        var opened = await Source.OpenAsync(key, CancellationToken.None);

        opened.ShouldBeNull();
    }

    private void IgnoreWithoutVersions()
    {
        if (!HasVersions)
        {
            Assert.Ignore("HasVersions is false: this source gives no versions.");
        }
    }

    private bool IsRightVersion(string? version) =>
        HasVersions ? version is not null && VersionForm().IsMatch(version) : version is null;

    private async Task<(string Kept, string Deleted)> AddTwoAndDeleteOneAsync()
    {
        var kept = NewKey();
        var deleted = NewKey();
        await AddAsync(kept, Bytes("one"), ContentType);
        await AddAsync(deleted, Bytes("two"), ContentType);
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

    private async Task<IReadOnlyList<string>> ListKeysAsync() => (await ListAsync()).Select(file => file.Key).ToList();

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

    // Fails the test when there is nothing at key.
    private async Task<(byte[] Content, string ContentType, string? Version)> OpenAsync(string key)
    {
        var file = (await Source.OpenAsync(key, CancellationToken.None)).ShouldNotBeNull();
        await using var content = file.Content;
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy);
        return (copy.ToArray(), file.ContentType, file.Version);
    }

    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

    // Larger than a copy buffer, and not valid text.
    private static byte[] Binary(int seed)
    {
        var bytes = new byte[300_000];
        new Random(seed).NextBytes(bytes);
        (bytes[0], bytes[1], bytes[2]) = (0x00, 0xFF, 0xFE);
        return bytes;
    }

    [GeneratedRegex(@"^[0-9A-Za-z]{1,32}\z", RegexOptions.None, 1000)]
    private static partial Regex VersionForm();
}
