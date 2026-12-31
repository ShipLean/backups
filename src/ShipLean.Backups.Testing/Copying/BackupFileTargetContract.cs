using System.Text;

namespace ShipLean.Backups.Testing.Copying;

// Behaviour every IBackupFileTarget must have. A subclass supplies the target and reads back what it stored.
[TestFixture]
public abstract class BackupFileTargetContract
{
    // Every test asks once and uses keys of its own, so this may be the same target each time.
    protected abstract IBackupFileTarget Create();

    // What the app holds at key: the bytes and their content type, or null when there is nothing.
    protected abstract Task<BackupFileContent?> ReadAsync(IBackupFileTarget target, string key);

    // A key no test has used, in the form the app's keys have.
    protected virtual string NewKey() => $"contract/{Guid.NewGuid():N}";

    [Test]
    public async Task Put_WhenExistsChecked_ShouldBeTrue()
    {
        var target = Create();
        var key = NewKey();

        await target.PutAsync(key, Bytes("the file"), "image/png", CancellationToken.None);

        (await target.ExistsAsync(key, CancellationToken.None)).ShouldBeTrue();
        (await StoredAsync(target, key)).ShouldBe(("the file", "image/png"));
    }

    [Test]
    public async Task Put_WhenReplacing_ShouldKeepLatest()
    {
        var target = Create();
        var key = NewKey();
        await target.PutAsync(key, Bytes("a longer first one"), "text/plain", CancellationToken.None);

        await target.PutAsync(key, Bytes("second"), "image/png", CancellationToken.None);

        (await StoredAsync(target, key)).ShouldBe(("second", "image/png"));
    }

    [Test]
    public async Task Exists_WhenTheKeyIsUnknown_ShouldBeFalse()
    {
        var target = Create();
        var key = NewKey();
        await target.PutAsync(key + "-longer", Bytes("one"), "text/plain", CancellationToken.None);

        var exists = await target.ExistsAsync(key, CancellationToken.None);

        exists.ShouldBeFalse();
    }

    private async Task<(string Text, string ContentType)?> StoredAsync(IBackupFileTarget target, string key)
    {
        var file = await ReadAsync(target, key);
        if (file is null)
        {
            return null;
        }

        await using var content = file.Content;
        using var reader = new StreamReader(content, Encoding.UTF8);
        return (await reader.ReadToEndAsync(), file.ContentType);
    }

    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));
}
