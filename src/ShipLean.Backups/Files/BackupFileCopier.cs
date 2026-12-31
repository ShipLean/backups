using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace ShipLean.Backups;

// Copies the app's files into the bucket, one at a time: each is wrapped in a BackupFileEnvelope, encrypted into a
// temporary file and uploaded, and the file is deleted when it closes. A listed file that can't be read (under FailRun),
// or a destination that fails to list or upload, throws and fails the run.
//
// It also deletes copies, so the rule throughout is that a copy stays unless it is clearly not needed. Every delete is of
// an object this run's own listing showed. A delete that fails is logged and left for the next run, which looks again.
public sealed partial class BackupFileCopier(
    IBackupCipher cipher, BackupTempFiles tempFiles, ILogger<BackupFileCopier> logger, IBackupFileSource? source = null)
    : IBackupFileCopier
{
    public async Task<FileCopyResult> CopyAsync(
        IBackupDestination destination, string prefix, int generation, string passphrase, CancellationToken cancellationToken)
    {
        // An app may copy no files.
        if (source is null)
        {
            return new FileCopyResult(0, 0, 0, 0);
        }

        var rules = source.Rules;
        var keepOld = rules.NewPassphrase == NewPassphraseRule.KeepOldCopies;

        // With KeepOldCopies a copy in any generation counts, and older versions go from every generation. Otherwise only
        // the current one does: older generations open with older passphrases and go as a whole.
        var layout = BackupObjectNames.FilePrefix(prefix, rules.Versioned);
        var counted = keepOld ? layout : string.Create(CultureInfo.InvariantCulture, $"{layout}g{generation}/");

        // The bucket is listed before the source is read, so a copy made after the source was read is never deleted.
        var held = new HeldCopies(prefix, rules.Versioned);
        await foreach (var copy in ListCopiesAsync(destination, prefix, counted, cancellationToken))
        {
            held.Add(copy);
        }

        // Deleted keys are read before the files: one put back in between is in both lists, and stays.
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var key in source.ListDeletedAsync(cancellationToken))
        {
            deleted.Add(key);
        }

        // The files are copied as they are listed, unless there is something to delete first.
        var files = source.ListAsync(cancellationToken);
        var removed = 0;
        if (deleted.Count > 0)
        {
            // A deleted file's copies go in every generation, and in both layouts in case the source has changed whether
            // it has versions. Of the generations listed above, only what was seen then goes.
            var elsewhere = new List<ListedCopy>();
            var otherLayout = BackupObjectNames.FilePrefix(prefix, !rules.Versioned);
            string[] folders = keepOld ? [otherLayout] : [layout, otherLayout];
            foreach (var folder in folders)
            {
                var copies = ListCopiesAsync(destination, prefix, folder, cancellationToken)
                    .Where(copy => deleted.Contains(copy.Key) && !copy.ObjectKey.StartsWith(counted, StringComparison.Ordinal));
                elsewhere.AddRange(await copies.ToListAsync(cancellationToken));
            }

            var listed = await files.ToListAsync(cancellationToken);
            deleted.ExceptWith(listed.Select(file => file.Key));
            var doomed = deleted.SelectMany(held.Of)
                .Concat(elsewhere.Where(copy => deleted.Contains(copy.Key)).Select(copy => copy.ObjectKey));
            removed = await DeleteAsync(destination, doomed, cancellationToken);
            files = listed.ToAsyncEnumerable();
        }

        var copied = 0;
        var missing = 0;
        long bytes = 0;
        var uploaded = new HashSet<string>(StringComparer.Ordinal);
        var older = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var file in files.WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckVersion(rules, file.Key, file.Version);
            var version = file.Version;
            if (!held.Holds(file))
            {
                var content = await source.OpenAsync(file.Key, cancellationToken);
                if (content is null)
                {
                    if (rules.Unreadable == UnreadableFileRule.FailRun)
                    {
                        throw new BackupFileUnreadableException(file.Key);
                    }

                    missing++;
                    continue;
                }

                bytes += await UploadAsync(destination, prefix, generation, passphrase, file.Key, content, cancellationToken);
                copied++;
                version = content.Version;
                var copy = new BackupFile(file.Key, version);
                held.AddUploaded(generation, copy);
                uploaded.Add(BackupObjectNames.File(prefix, generation, copy));
            }

            // A newer version stays: another run may have made it.
            if (version is not null)
            {
                older.UnionWith(held.OlderThan(file.Key, version));
            }
        }

        // Older versions go only once the newer ones are seen to be there.
        uploaded.ExceptWith(older);
        await CheckStoredAsync(destination, string.Create(CultureInfo.InvariantCulture, $"{layout}g{generation}/"), uploaded, cancellationToken);
        removed += await DeleteAsync(destination, older, cancellationToken);
        return new FileCopyResult(copied, bytes, missing, removed);
    }

    public async Task<int> RemoveUnusedGenerationsAsync(
        IBackupDestination destination, string prefix, int current, IReadOnlySet<int> kept, CancellationToken cancellationToken)
    {
        // Without the rule, an old generation may hold the only copy of a file.
        if (source is not { Rules.RemoveUnusedGenerations: true })
        {
            return 0;
        }

        var doomed = new List<string>();
        foreach (var versioned in new[] { false, true })
        {
            var folder = BackupObjectNames.FilePrefix(prefix, versioned);
            await foreach (var copy in ListCopiesAsync(destination, prefix, folder, cancellationToken))
            {
                if (copy.Generation < current && !kept.Contains(copy.Generation))
                {
                    doomed.Add(copy.ObjectKey);
                }
            }
        }

        return await DeleteAsync(destination, doomed, cancellationToken);
    }

    // An upload that went well can still be gone: a drive that was away for a moment took it on the local disk, under the
    // mount point, where nobody sees it once the drive is back.
    private static async Task CheckStoredAsync(
        IBackupDestination destination, string folder, HashSet<string> uploaded, CancellationToken cancellationToken)
    {
        if (uploaded.Count == 0)
        {
            return;
        }

        await foreach (var stored in destination.ListAsync(folder, cancellationToken))
        {
            uploaded.Remove(stored.Key);
        }

        if (uploaded.Count > 0)
        {
            throw new BackupDestinationException(
                $"{uploaded.Count} of the files copied in this run are not at the destination, such as '{uploaded.First()}'. "
                + "If it is a network drive, it may have been away for a while. The next run copies them again.");
        }
    }

    // The file copies under a folder. A name that doesn't parse is not ours to count or delete.
    private static async IAsyncEnumerable<ListedCopy> ListCopiesAsync(
        IBackupDestination destination, string prefix, string folder, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var listed = destination.ListAsync(folder, cancellationToken);
        await foreach (var objectKey in listed.Select(held => held.Key).WithCancellation(cancellationToken))
        {
            if (BackupObjectNames.TryParseFile(prefix, objectKey, out var generation, out var key, out var version))
            {
                yield return new ListedCopy(objectKey, generation, key, version);
            }
        }
    }

    // A version that doesn't fit the rules would name the copy for the wrong layout: it would never be found again, and
    // older copies would be judged by it.
    private static void CheckVersion(BackupFileRules rules, string key, string? version)
    {
        if (rules.Versioned ? !BackupFileKey.IsVersion(version) : version is not null)
        {
            throw new InvalidOperationException(
                $"The file source's rules and the version it gave for '{key}' don't agree on whether it has versions.");
        }
    }

    // Disposes the content. The copy is named by the version of the bytes in it, which may be newer than the one listed.
    private async Task<long> UploadAsync(
        IBackupDestination destination, string prefix, int generation, string passphrase, string key, BackupFileContent content,
        CancellationToken cancellationToken)
    {
        FileStream? temp = null;
        try
        {
            var file = new BackupFile(key, content.Version);
            await using (var bytes = content.Content)
            {
                CheckVersion(source!.Rules, key, file.Version);
                temp = tempFiles.Create();
                await using var encryptor = cipher.OpenEncryptor(temp, passphrase);
                await BackupFileEnvelope.WriteAsync(encryptor, file, content.ContentType, bytes, cancellationToken);
            }

            var size = temp.Length;
            temp.Position = 0;
            await destination.PutAsync(BackupObjectNames.File(prefix, generation, file), temp, cancellationToken);
            return size;
        }
        finally
        {
            if (temp is not null)
            {
                await temp.DisposeAsync();
            }
        }
    }

    // Returns how many went.
    private async Task<int> DeleteAsync(IBackupDestination destination, IEnumerable<string> objectKeys, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var objectKey in objectKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await destination.DeleteAsync(objectKey, cancellationToken);
                removed++;
            }
            catch (BackupDestinationException exception)
            {
                // The message holds no secret; what is inside it might.
                LogDeleteFailed(objectKey, exception.Message);
            }
        }

        return removed;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete the file copy {ObjectKey}, the next run tries again: {Reason}")]
    private partial void LogDeleteFailed(string objectKey, string reason);
}
