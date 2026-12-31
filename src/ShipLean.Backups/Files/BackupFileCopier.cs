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

        // The bucket is listed before the source is read, so a copy made after the source was read is never deleted.
        var held = await ListCopiesAsync(destination, prefix, rules.Versioned, cancellationToken);

        // Deleted keys are read before the files: one put back in between is in both lists, and stays.
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var key in source.ListDeletedAsync(cancellationToken))
        {
            deleted.Add(key);
        }

        // A deleted file's copies go in both layouts, in case the source has changed whether it has versions.
        var otherLayout = deleted.Count == 0 ? [] : await ListCopiesAsync(destination, prefix, !rules.Versioned, cancellationToken);

        var files = await ListFilesAsync(source, cancellationToken);

        deleted.ExceptWith(files.Keys);
        var removed = await DeleteAsync(
            destination, held.Concat(otherLayout).Where(copy => deleted.Contains(copy.Key)), cancellationToken);

        var copiesByKey = held.ToLookup(copy => copy.Key, StringComparer.Ordinal);
        var keepOld = rules.NewPassphrase == NewPassphraseRule.KeepOldCopies;
        var copied = 0;
        var missing = 0;
        long bytes = 0;
        foreach (var (key, listedVersion) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // With KeepOldCopies a copy in any generation counts, and older versions go from every generation. Otherwise
            // only the current one does: older generations open with older passphrases and go as a whole.
            var copies = copiesByKey[key].Where(copy => keepOld || copy.Generation == generation).ToList();
            var version = listedVersion;
            if (!copies.Exists(copy => string.Equals(copy.Version, listedVersion, StringComparison.Ordinal)))
            {
                var content = await source.OpenAsync(key, cancellationToken);
                if (content is null)
                {
                    if (rules.Unreadable == UnreadableFileRule.FailRun)
                    {
                        throw new BackupFileUnreadableException(key);
                    }

                    missing++;
                    continue;
                }

                bytes += await UploadAsync(destination, prefix, generation, passphrase, key, content, cancellationToken);
                copied++;
                version = content.Version;
            }

            // Only now that the bucket holds this version. A newer one stays: another run may have made it.
            if (version is not null)
            {
                removed += await DeleteAsync(
                    destination,
                    copies.Where(copy => copy.Version is not null && string.CompareOrdinal(copy.Version, version) < 0),
                    cancellationToken);
            }
        }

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

        var unversioned = await ListCopiesAsync(destination, prefix, versioned: false, cancellationToken);
        var versioned = await ListCopiesAsync(destination, prefix, versioned: true, cancellationToken);
        return await DeleteAsync(
            destination,
            unversioned.Concat(versioned).Where(copy => copy.Generation < current && !kept.Contains(copy.Generation)),
            cancellationToken);
    }

    // The file copies under one layout's folder. A name that doesn't parse is not ours to count or delete.
    private static async Task<List<Copy>> ListCopiesAsync(
        IBackupDestination destination, string prefix, bool versioned, CancellationToken cancellationToken)
    {
        var copies = new List<Copy>();
        var listed = destination.ListAsync(BackupObjectNames.FilePrefix(prefix, versioned), cancellationToken);
        await foreach (var objectKey in listed.Select(held => held.Key).WithCancellation(cancellationToken))
        {
            if (BackupObjectNames.TryParseFile(prefix, objectKey, out var generation, out var key, out var version))
            {
                copies.Add(new Copy(objectKey, generation, key, version));
            }
        }

        return copies;
    }

    // Each listed key once, with the latest version it was listed with.
    private static async Task<Dictionary<string, string?>> ListFilesAsync(
        IBackupFileSource files, CancellationToken cancellationToken)
    {
        var listed = new Dictionary<string, string?>(StringComparer.Ordinal);
        await foreach (var file in files.ListAsync(cancellationToken))
        {
            if (!listed.TryGetValue(file.Key, out var version) || string.CompareOrdinal(version, file.Version) < 0)
            {
                listed[file.Key] = file.Version;
            }
        }

        return listed;
    }

    // Disposes the content. The copy is named by the version of the bytes in it, which may be newer than the one listed.
    private async Task<long> UploadAsync(
        IBackupDestination destination, string prefix, int generation, string passphrase, string key, BackupFileContent content,
        CancellationToken cancellationToken)
    {
        await using var temp = tempFiles.Create();
        var file = new BackupFile(key, content.Version);
        await using (var bytes = content.Content)
        {
            // A wrong version would put the copy in the wrong layout, where older copies are judged by it.
            if (file.Version is null == source!.Rules.Versioned)
            {
                throw new InvalidOperationException(
                    $"The file source's rules and the version it gave for '{key}' don't agree on whether it has versions.");
            }

            await using var encryptor = cipher.OpenEncryptor(temp, passphrase);
            await BackupFileEnvelope.WriteAsync(encryptor, file, content.ContentType, bytes, cancellationToken);
        }

        var size = temp.Length;
        temp.Position = 0;
        await destination.PutAsync(BackupObjectNames.File(prefix, generation, file), temp, cancellationToken);
        return size;
    }

    // Returns how many went.
    private async Task<int> DeleteAsync(IBackupDestination destination, IEnumerable<Copy> copies, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var objectKey in copies.Select(copy => copy.ObjectKey))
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

    private sealed record Copy(string ObjectKey, int Generation, string Key, string? Version);
}
