using System.Runtime.CompilerServices;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Files;

// The in-memory files, with the changes a test makes while the copier reads them.
internal sealed class ScriptedFiles(InMemoryBackupFiles inner) : IBackupFileSource
{
    public BackupFileRules Rules => inner.Rules;

    // When set, listed in place of what the files hold.
    public IReadOnlyList<BackupFile>? Listed { get; set; }

    // When set, what every open gives.
    public BackupFileContent? Opened { get; set; }

    // Runs once, after whichever of the two listings the copier reads first.
    public Func<Task> BetweenListings { get; set; } = () => Task.CompletedTask;

    private bool _listingRead;

    public Func<string, Task> BeforeOpen { get; set; } = _ => Task.CompletedTask;

    public async IAsyncEnumerable<BackupFile> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Listed is null)
        {
            await foreach (var file in inner.ListAsync(cancellationToken))
            {
                yield return file;
            }
        }
        else
        {
            foreach (var file in Listed)
            {
                yield return file;
            }
        }

        await ListingReadAsync();
    }

    public async IAsyncEnumerable<string> ListDeletedAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var key in inner.ListDeletedAsync(cancellationToken))
        {
            yield return key;
        }

        await ListingReadAsync();
    }

    public async Task<BackupFileContent?> OpenAsync(string key, CancellationToken cancellationToken)
    {
        await BeforeOpen(key);
        return Opened ?? await inner.OpenAsync(key, cancellationToken);
    }

    private async Task ListingReadAsync()
    {
        if (!_listingRead)
        {
            _listingRead = true;
            await BetweenListings();
        }
    }
}
