namespace ShipLean.Backups.Cli;

// restore-blobs --in <folder | file.tar.slbk> [--overwrite]. Each object is decrypted fully into a temp file and read
// before anything is put, so a bad object puts nothing. Keys already in the store are skipped unless --overwrite. Of
// the copies of one key in the folder the newest wins, and when that one can't be restored no older one is put: a later
// run would skip the key and leave the older copy there. After a failure the advice is to run the same command again: a
// run without --overwrite after one with it would skip the files the first one didn't get to replace. One instance does
// one run.
internal sealed class RestoreBlobsVerb(
    IBackupCipher cipher, IBackupFileTarget target, BackupTempFiles tempFiles, BackupsOptions options, bool overwrite,
    TextWriter output, TextWriter error)
{
    private const string ArchiveSuffix = ".tar" + CliFiles.Suffix;

    private const string ArchiveAdvice = $"An app that keeps its files in the backup itself has them in the newest {ArchiveSuffix} file: give that file as --in.";

    // The keys this run has put, each with the version it put.
    private readonly Dictionary<string, string?> _put = new(StringComparer.Ordinal);
    // The keys whose newest copy failed, each with that copy's path.
    private readonly Dictionary<string, string> _unrestored = new(StringComparer.Ordinal);
    private int _restored;
    private int _skipped;
    private int _failed;
    private int _undecrypted;
    private bool _diskFailed;
    private bool _heldBack;
    private string _folder = ".";

    private string DiskAdvice => $"If a disk is full, free space, or set {options.SettingsPrefix}TEMP to a folder with room.";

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

        _folder = folder;
        // A whole destination may be downloaded, and what its runs stored isn't a file to restore here.
        var names = new BackupObjectNames(options);
        var runs = objects.Where(path => RestoreCopy.IsRun(names, path)).ToList();
        if (runs.Count == objects.Count)
        {
            await error.WriteLineAsync($"{folder}: it holds database backups only, so there was nothing to restore. {ArchiveAdvice}");
            return 2;
        }

        foreach (var copy in RestoreCopy.NewestFirst(objects.Except(runs, StringComparer.Ordinal).ToList()))
        {
            await TryAsync(copy.Path, copy.Key, () => RestoreObjectAsync(copy.Path, passphrase, cancellationToken));
        }

        if (runs.Count > 0)
        {
            await output.WriteLineAsync($"Database backups left alone: {runs.Count}. decrypt-backup gives a database back.");
        }

        // An app may have moved its files into the archive since these copies were made. Then the newest run holds the
        // files, and success here would hide that they are missing.
        var filesInArchive = false;
        if (RestoreCopy.NewestRun(runs) is { } newest && newest.EndsWith(ArchiveSuffix, StringComparison.Ordinal))
        {
            await TryAsync(newest, null, async () => filesInArchive = await HoldsFilesAsync(newest, passphrase, cancellationToken));
        }

        await ReportAsync();
        await AdviseAsync();
        if (filesInArchive)
        {
            await error.WriteLineAsync($"{RestoreCopy.NewestRun(runs)}: the newest backup holds files too, and they were not restored. {ArchiveAdvice}");
        }

        return _failed == 0 && !filesInArchive ? 0 : 1;
    }

    // False when the archive holds only a database and folders.
    private async Task<bool> HoldsFilesAsync(string path, string passphrase, CancellationToken cancellationToken)
    {
        await using var plain = tempFiles.Create();
        await DecryptAsync(path, plain, passphrase, cancellationToken);
        return await new BackupArchiveReader(plain).ReadAsync(cancellationToken)
            .AnyAsync(entry => entry.Kind == BackupArchiveEntryKind.File, cancellationToken);
    }

    // Counts and prints what goes wrong with one object, so that the rest still gets its turn.
    private async Task TryAsync(string path, string? key, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (ex is BackupDecryptException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _failed++;
            if (key is not null)
            {
                _unrestored.TryAdd(key, path);
            }

            _undecrypted += ex is BackupDecryptException ? 1 : 0;
            _diskFailed |= ex is IOException;
            await error.WriteLineAsync($"{path}: {ex.Message}");
            if (ex is InvalidDataException && path.EndsWith(ArchiveSuffix, StringComparison.Ordinal))
            {
                await error.WriteLineAsync("If this is a backup's archive, give the file itself as --in to restore the files in it.");
            }
        }
    }

    private async Task AdviseAsync()
    {
        if (_undecrypted > 0)
        {
            await error.WriteLineAsync($"Files that could not be decrypted: {_undecrypted}. They need another passphrase, or they are damaged.");
            await error.WriteLineAsync("- Files of another generation (g1, g2, ...): run the same command again with that generation's passphrase. Files of the other generations fail in each run; that is expected.");
            await error.WriteLineAsync("- A damaged file: download it again and run the same command again.");
        }

        if (_failed > _undecrypted)
        {
            await error.WriteLineAsync("Fix the errors above, then run the same command again. Take out of the folder what isn't one of the app's files.");
        }

        if (_diskFailed)
        {
            await error.WriteLineAsync(DiskAdvice);
        }

        if (_heldBack)
        {
            await error.WriteLineAsync("An older copy is restored only once the newer one is out of the folder. Take it out only if you can't get it back.");
        }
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
        catch (Exception ex) when (ex is BackupDecryptException or InvalidDataException)
        {
            await error.WriteLineAsync($"{path}: {ex.Message}");
            await error.WriteLineAsync(
                "Nothing was restored. Check that the passphrase is the one of the generation in the file's name, download the file again, or take another backup's file.");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"{path}: {ex.Message}");
            await error.WriteLineAsync(
                "Nothing was restored. Fix the error above, then run the same command again.");
            await error.WriteLineAsync(DiskAdvice);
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
            await error.WriteLineAsync("Fix the errors above, then run the same command again.");
        }

        return _failed == 0 ? 0 : 1;
    }

    private Task ReportAsync() =>
        output.WriteLineAsync($"Restored {_restored}, skipped {_skipped} (already in the store; not checked for being older), failed {_failed}.");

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

        // What this run put is compared by version, with or without --overwrite; no version sorts oldest.
        if (mine && string.CompareOrdinal(version, previous) <= 0)
        {
            _skipped++;
            return;
        }

        try
        {
            if (!mine && !overwrite && await target.ExistsAsync(key, cancellationToken))
            {
                _skipped++;
                return;
            }

            if (!mine && _unrestored.TryGetValue(key, out var newer))
            {
                _heldBack = true;
                await error.WriteLineAsync($"{path}: not restored, because the newer copy {Path.GetRelativePath(_folder, newer)} failed.");
                return;
            }

            await target.PutAsync(key, content, contentType, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _failed++;
            _unrestored.TryAdd(key, path);
            await error.WriteLineAsync($"{path}: the blob store refused '{key}': {ex.GetType().Name}: {ex.Message}");
            return;
        }

        _put[key] = version;
        if (mine)
        {
            _skipped++;
        }
        else
        {
            _restored++;
        }
    }
}
