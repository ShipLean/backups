namespace ShipLean.Backups.Testing.Copying;

// Behaviour every IBackupFileTarget must have. A subclass supplies the target and reads back what it stored. An app whose
// keys or content types are narrower than the ones used here overrides NewKey, LongerKey, ContentType and
// OtherContentType.
[TestFixture]
public abstract class BackupFileTargetContract
{
    // Every test asks once and uses keys of its own, so this may be the same target each time.
    protected abstract IBackupFileTarget Create();

    // What the app holds at key: the bytes and their content type, or null when there is nothing.
    protected abstract Task<BackupFileContent?> ReadAsync(IBackupFileTarget target, string key);

    // Two content types the app can store. An app with only one kind of file returns it for both.
    protected virtual string ContentType => "text/plain";

    protected virtual string OtherContentType => "image/png";

    // A key no test has used, in the form the app's keys have.
    protected virtual string NewKey() => $"contract/{Guid.NewGuid():N}";

    // A key that starts with key and goes on, to see that the two are not mixed up. Null when the app's keys can't do
    // that, as with keys of a fixed length.
    protected virtual string? LongerKey(string key) => key + "-longer";

    [Test]
    public async Task Put_WhenExistsChecked_ShouldBeTrue()
    {
        var target = Create();
        var key = NewKey();

        var content = Binary(1, 300_000);

        await target.PutAsync(key, new MemoryStream(content), OtherContentType, CancellationToken.None);

        (await target.ExistsAsync(key, CancellationToken.None)).ShouldBeTrue();
        var stored = await StoredAsync(target, key);
        stored.Content.ShouldBe(content);
        stored.ContentType.ShouldBe(OtherContentType);
    }

    [Test]
    public async Task Put_WhenReplacing_ShouldKeepLatest()
    {
        var target = Create();
        var key = NewKey();
        await target.PutAsync(key, new MemoryStream(Binary(2, 400_000)), ContentType, CancellationToken.None);
        var second = Binary(3, 200_000);

        await target.PutAsync(key, new MemoryStream(second), OtherContentType, CancellationToken.None);

        var stored = await StoredAsync(target, key);
        stored.Content.ShouldBe(second);
        stored.ContentType.ShouldBe(OtherContentType);
    }

    [Test]
    public async Task Exists_WhenTheKeyIsUnknown_ShouldBeFalse()
    {
        var target = Create();
        await target.PutAsync(NewKey(), new MemoryStream(Binary(4, 10)), ContentType, CancellationToken.None);

        var exists = await target.ExistsAsync(NewKey(), CancellationToken.None);

        exists.ShouldBeFalse();
    }

    [Test]
    public async Task Exists_WhenOnlyALongerKeyExists_ShouldBeFalse()
    {
        var target = Create();
        var key = NewKey();
        var longer = LongerKey(key);
        if (longer is null)
        {
            Assert.Ignore("LongerKey is null: no key of this app starts with another.");
        }

        await target.PutAsync(longer, new MemoryStream(Binary(4, 10)), ContentType, CancellationToken.None);

        var exists = await target.ExistsAsync(key, CancellationToken.None);

        exists.ShouldBeFalse();
    }

    // Fails the test when there is nothing at key.
    private async Task<(byte[] Content, string ContentType)> StoredAsync(IBackupFileTarget target, string key)
    {
        var file = (await ReadAsync(target, key)).ShouldNotBeNull();
        await using var content = file.Content;
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy);
        return (copy.ToArray(), file.ContentType);
    }

    // Not valid text; the sizes used are larger than a copy buffer.
    private static byte[] Binary(int seed, int length)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        (bytes[0], bytes[1], bytes[2]) = (0x00, 0xFF, 0xFE);
        return bytes;
    }
}
