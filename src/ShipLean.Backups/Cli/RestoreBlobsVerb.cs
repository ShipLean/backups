namespace ShipLean.Backups.Cli;

// restore-blobs --in <folder | file.tar.slbk> [--overwrite]. Each object is decrypted fully into a temp file and read
// before anything is put, so a bad object puts nothing. Keys already in the store are skipped unless --overwrite; of
// the versions of one key in the folder, the newest wins. One instance does one run.
internal sealed class RestoreBlobsVerb(
    IBackupCipher cipher, IBackupFileTarget target, BackupTempFiles tempFiles, bool overwrite, TextWriter output, TextWriter error)
{
    private const string ArchiveSuffix = ".tar" + CliFiles.Suffix;

    // The keys this run has put, each with the version it put.
    private readonly Dictionary<string, string?> _put = new(StringComparer.Ordinal);
    private int _restored;
    private int _skipped;
    private int _failed;

    public async Task<int> RunAsync(string input, string passphrase, CancellationToken cancellationToken)
    {
        if (Directory.Exists(input))
        {
            return await RestoreFolderAsync(input, passphrase, cancellationToken);
        }

        if (!File.Exists(input))
        {
            await error.WriteLineAsync($"{input}: no such folder.");
            await error.WriteLineAsync($"Give --in as a folder of downloaded {CliFiles.Suffix} objects, or a backup's {ArchiveSuffix} file.");
            return 2;
        }

        if (!input.EndsWith(ArchiveSuffix, StringComparison.Ordinal))
        {
            await error.WriteLineAsync($"{input}: not a folder or a {ArchiveSuffix} file.");
            await error.WriteLineAsync("Give --in the folder the object is in; a database is restored from what decrypt-backup writes.");
            return 2;
        }

        return await RestoreArchiveAsync(input, passphrase, cancellationToken);
    }

    private async Task<int> RestoreFolderAsync(string folder, string passphrase, CancellationToken cancellationToken)
    {
        var objects = CliFiles.ObjectsUnder(folder);
        if (objects.Count == 0)
        {
            await error.WriteLineAsync($"{folder}: no {CliFiles.Suffix} files found.");
            await error.WriteLineAsync("Download the objects from the backup destination into this folder first.");
            return 2;
        }

        var undecrypted = 0;
        foreach (var path in objects)
        {
            try
            {
                await RestoreObjectAsync(path, passphrase, cancellationToken);
            }
            catch (Exception ex) when (ex is BackupDecryptException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                _failed++;
                undecrypted += ex is BackupDecryptException ? 1 : 0;
                await error.WriteLineAsync($"{path}: {ex.Message}");
                if (ex is InvalidDataException && path.EndsWith(ArchiveSuffix, StringComparison.Ordinal))
                {
                    await error.WriteLineAsync($"If this is a backup's archive, give the file itself as --in to restore the files in it.");
                }
            }
        }

        await ReportAsync();
        if (undecrypted > 0)
        {
            await error.WriteLineAsync(
                "A wrong passphrase and a damaged file look the same. Each generation (g1, g2, ...) has its own passphrase: run once for each, oldest first, with --overwrite after the first. Download a damaged file again.");
        }

        if (_failed > undecrypted)
        {
            await error.WriteLineAsync("Fix what the messages name, then run again with --overwrite so that no older version of a file stays.");
        }

        return _failed == 0 ? 0 : 1;
    }

    private async Task<int> RestoreArchiveAsync(string path, string passphrase, CancellationToken cancellationToken)
    {
        await using var plain = tempFiles.Create();
        try
        {
            await DecryptAsync(path, plain, passphrase, cancellationToken);
            // The cipher has proved the archive whole; this proves every entry good before the first one is put.
            await new BackupArchiveReader(plain).CheckAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is BackupDecryptException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"{path}: {ex.Message}");
            await error.WriteLineAsync(
                "Nothing was restored. Check that the passphrase is the one of the generation in the file's name, download the file again, or take another backup's file.");
            return 1;
        }

        plain.Seek(0, SeekOrigin.Begin);
        await foreach (var entry in new BackupArchiveReader(plain).ReadAsync(cancellationToken))
        {
            if (entry.Kind != BackupArchiveEntryKind.File)
            {
                continue;
            }

            await PutAsync(path, new BackupFile(entry.Name), entry.ContentType!, entry.Content, cancellationToken);
        }

        await ReportAsync();
        await output.WriteLineAsync(
            "The database and any folders in the archive were not restored: decrypt-backup gives them as a .tar file.");
        if (_failed > 0)
        {
            await error.WriteLineAsync("Fix what the messages name, then run the command again.");
        }

        return _failed == 0 ? 0 : 1;
    }

    private Task ReportAsync() =>
        output.WriteLineAsync($"Restored {_restored}, skipped {_skipped} (already in the store), failed {_failed}.");

    private async Task DecryptAsync(string path, FileStream plain, string passphrase, CancellationToken cancellationToken)
    {
        await using (var encrypted = File.OpenRead(path))
        {
            await cipher.DecryptAsync(encrypted, plain, passphrase, cancellationToken);
        }

        plain.Seek(0, SeekOrigin.Begin);
    }

    private async Task RestoreObjectAsync(string path, string passphrase, CancellationToken cancellationToken)
    {
        await using var plain = tempFiles.Create();
        await DecryptAsync(path, plain, passphrase, cancellationToken);
        var (file, contentType, content) = await BackupFileEnvelope.ReadAsync(plain, cancellationToken);
        await PutAsync(path, file, contentType, content, cancellationToken);
    }

    // A key counts once as restored, whichever order its versions come in; the others count as skipped.
    private async Task PutAsync(string path, BackupFile file, string contentType, Stream content, CancellationToken cancellationToken)
    {
        var (key, version) = (file.Key, file.Version);
        var mine = _put.TryGetValue(key, out var previous);
        var otherVersion = mine && (previous is not null || version is not null);
        try
        {
            // What this run put is compared by version, with or without --overwrite; no version sorts oldest.
            var skip = otherVersion
                ? string.CompareOrdinal(version, previous) <= 0
                : !overwrite && await target.ExistsAsync(key, cancellationToken);
            if (skip)
            {
                _skipped++;
                return;
            }

            await target.PutAsync(key, content, contentType, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _failed++;
            await error.WriteLineAsync($"{path}: the blob store refused '{key}': {ex.GetType().Name}: {ex.Message}");
            return;
        }

        _put[key] = version;
        if (otherVersion)
        {
            _skipped++;
        }
        else
        {
            _restored++;
        }
    }
}
