# Files

To back up files that live outside the database, implement `IBackupFileSource` and register it with `UseFiles<T>()`. Folders that are small and belong with the database, such as a key ring, need no source: add them with `AddFolder`.

**Don't copy files that are already on S3 to S3.** If your app's file store is an S3 bucket, don't register a source for it. Tell the person who runs the app that the backup doesn't hold those files, and that they should turn on versioning for that bucket, which protects against deleted and overwritten files. The package doesn't check this for you.

## The source

```csharp
using System.Runtime.CompilerServices;
using ShipLean.Backups;

// Files in a folder on disk, with the content type taken as binary.
public sealed class AppFiles : IBackupFileSource
{
    private const string Root = "/data/files";

    public BackupFileRules Rules { get; } = new(AppBackups.FilesMode);

    public async IAsyncEnumerable<BackupFile> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        foreach (var path in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A file that is still being written, or that a killed write left behind.
            if (path.EndsWith(".tmp", StringComparison.Ordinal))
            {
                continue;
            }

            yield return new BackupFile(Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/'));
        }
    }

    // Name here the keys your app has deleted, so their copies go. This app never says so.
    public IAsyncEnumerable<string> ListDeletedAsync(CancellationToken cancellationToken) =>
        AsyncEnumerable.Empty<string>();

    public Task<BackupFileContent?> OpenAsync(string key, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Root, key);
        return Task.FromResult(File.Exists(path)
            ? new BackupFileContent(File.OpenRead(path), "application/octet-stream")
            : null);
    }
}
```

What the package expects of it:

- A key is a relative path with `/`, with no empty, `.` or `..` part, no backslash and no `.tmp` ending. A listed key that ends in `.tmp` fails the run.
- Don't list half-written files. Write a file under a name that `ListAsync` leaves out, such as one ending in `.tmp`, and rename it when it is whole.
- `ListDeletedAsync` names keys whose copies must go. A key that only disappears from `ListAsync` keeps its copy. Keep naming a deleted key on every run, because a delete that failed is tried again only if the key is named again. Without versions, never use a deleted key again.
- `OpenAsync` is called while `ListAsync` is still being read, and files are uploaded in between. Give the two a database connection each, and hold no lock or transaction across them.
- With `InRunArchive`, a key or content type can't hold a line feed. A file that changes size while it goes into the archive is cut at the length it had at first; one that gets shorter fails the run.

The `ShipLean.Backups.Testing` package has `BackupFileSourceContract`, a set of NUnit tests for your source, and `BackupFileTargetContract` for the target that restores into it. Derive from each and fill in the abstract members.

## Choose the rules

`BackupFileRules` has five choices. The first value in each row is the default.

| Choice | Options | Pick the second when |
|---|---|---|
| `mode` (no default) | `OneObjectPerFile`: each file is its own object, copied once. `InRunArchive`: every run puts the database and all the files in one `.tar` object. | The files are few and small, and you want each backup to stand alone, with the files as they were then. Every run uploads all of them again. Change it for the restore commands at the same time. |
| `versioned` | `false`: a key is copied once. `true`: each file carries a version, and a new version is copied again. Then the older copy goes. | A file under the same key can be replaced. Without versions the backup keeps the first copy. |
| `newPassphrase` | `CopyAgain`: after a passphrase change every file is copied again under the new one. `KeepOldCopies`: a file that has a copy under an older passphrase isn't copied again. | Copying everything again costs too much. The person restoring then needs every old passphrase that is still in use. |
| `removeUnusedGenerations` | `false`: copies made under old passphrases stay. `true`: after a successful run, they are removed once no kept backup uses that passphrase. Needs `CopyAgain`. | You use `CopyAgain` and don't want the old copies to stay. Nothing is removed while a run had files it couldn't read. |
| `unreadable` | `FailRun`: a listed file that can't be opened fails the run. `CountAndContinue`: the run counts it as missing and goes on. | Some listed files are gone for good and that mustn't stop backups. |

`InRunArchive` uses only `unreadable`. The other choices have no effect there.

## Versions

A version is 1 to 32 letters and digits that sort oldest first. **A key must never get a version it had before,** not even after a delete or a restored database, because the copy already there would be taken for the new one. Take the version from the time of the save, such as a `saved_at` column written as `yyyyMMddHHmmssfffffff` in UTC. A counter in the database doesn't do.

## What a restore gives back when files change

With `OneObjectPerFile`, the destination holds the newest copy of each file, not its history. If you restore last week's database, you get today's files. A file that was replaced since then comes back in its new form, and a deleted file that was named in `ListDeletedAsync` doesn't come back at all. Only with `CopyAgain` can an older passphrase's copies still hold an older version, until those copies are removed.

Pruning old backups doesn't remove file copies. With `InRunArchive`, each backup has its own files, and they go when that backup is pruned.

If your app promises to erase a file, also read [versioned buckets](destinations.md#versioned-buckets).
