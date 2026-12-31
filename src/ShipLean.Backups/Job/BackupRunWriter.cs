using Microsoft.Extensions.Logging;
using ShipLean.Backups.Registration;

namespace ShipLean.Backups.Job;

// Writes what a run stores as one encrypted object: the database copy alone, or, when the app has folders or puts its
// files in the archive, a tar archive of all of them. It returns only when everything was written and closed without an
// exception. That matters: closing the encryptor or the archive after a failure still writes a valid end, so half a
// backup would decrypt like a whole one. Nothing here catches an error and carries on.
internal sealed class BackupRunWriter(
    BackupsOptions options,
    IBackupDatabase database,
    IBackupCipher cipher,
    BackupTempFiles tempFiles,
    IEnumerable<BackupFolderSource> folderSources,
    ILogger<BackupRunWriter> logger,
    IBackupFileSource? source = null)
{
    private const string EncryptStep = "The encryption could not start";
    private const string DumpStep = "The database dump failed";
    private const string FolderStep = "Copying the folders failed";
    private const string FinishStep = "The backup file could not be finished";
    private const string ArchiveExtension = "tar";

    private readonly IReadOnlyList<BackupFolder> _folders = folderSources.Select(s => s.Folder).OfType<BackupFolder>().ToList();

    private bool FilesGoInArchive => source?.Rules.Mode == FileCopyMode.InRunArchive;

    private bool IsArchive => _folders.Count > 0 || FilesGoInArchive;

    public string Extension => IsArchive ? ArchiveExtension : database.Extension;

    // step is told what is being done, for the message of a failure. The result counts the files put in the archive.
    public async Task<BackupOutcome> WriteAsync(Stream output, BackupConfig snapshot, Action<string> step, CancellationToken cancellationToken)
    {
        step(EncryptStep);
        await using var encryptor = cipher.OpenEncryptor(output, snapshot.Passphrase);
        step(DumpStep);
        if (!IsArchive)
        {
            await database.CopyAsync(encryptor, cancellationToken);
            step(FinishStep);
            return new BackupOutcome(0, 0, 0);
        }

        await using var archive = new BackupArchiveWriter(encryptor);
        // A tar entry starts with its length, so the copy is made before it goes in.
        await using (var copy = tempFiles.Create())
        {
            await database.CopyAsync(copy, cancellationToken);
            copy.Position = 0;
            await archive.AddDatabaseAsync(database.Extension, copy, cancellationToken);
        }

        step(FolderStep);
        foreach (var folder in _folders)
        {
            await AddFolderAsync(archive, folder, cancellationToken);
        }

        var files = new BackupOutcome(0, 0, 0);
        if (snapshot.IncludeFiles && FilesGoInArchive)
        {
            step($"Copying the {options.FilesName} failed");
            files = await AddFilesAsync(archive, source!, cancellationToken);
        }

        step(FinishStep);
        return files;
    }

    private async Task AddFolderAsync(BackupArchiveWriter archive, BackupFolder folder, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder.Path))
        {
            if (folder.Required)
            {
                throw new IOException($"The folder '{folder.Name}' is missing or can't be opened: {folder.Path}");
            }

            logger.LogInformation("The folder {Folder} is not there, so it is left out of the backup", folder.Name);
            return;
        }

        try
        {
            // Every file, hidden ones too, and one that can't be read is an error.
            var paths = Directory.EnumerateFiles(folder.Path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(folder.Path, path).Replace(Path.DirectorySeparatorChar, '/');
                await using var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                await AddAsync(() => archive.AddFolderFileAsync(folder.Name, relative, content, cancellationToken));
            }
        }
        catch (UnauthorizedAccessException exception)
        {
            // Its message names the path and nothing else, and an admin needs it to fix the permissions.
            throw new IOException($"The folder '{folder.Name}' can't be read: {exception.Message}");
        }
    }

    private async Task<BackupOutcome> AddFilesAsync(BackupArchiveWriter archive, IBackupFileSource files, CancellationToken cancellationToken)
    {
        // A list read while the app writes can name a key twice, and an archive holds a name once.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var copied = 0;
        var missing = 0;
        long bytes = 0;
        await foreach (var file in files.ListAsync(cancellationToken).WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(file.Key))
            {
                continue;
            }

            var content = await files.OpenAsync(file.Key, cancellationToken);
            if (content is null)
            {
                if (files.Rules.Unreadable == UnreadableFileRule.FailRun)
                {
                    throw new BackupFileUnreadableException(file.Key);
                }

                missing++;
                continue;
            }

            bytes += await AddFileAsync(archive, file.Key, content, cancellationToken);
            copied++;
        }

        return new BackupOutcome(copied, bytes, missing);
    }

    // Disposes the content. Returns how many bytes went in.
    private async Task<long> AddFileAsync(
        BackupArchiveWriter archive, string key, BackupFileContent content, CancellationToken cancellationToken)
    {
        await using var stream = content.Content;
        if (stream.CanSeek)
        {
            var length = stream.Length - stream.Position;
            await AddAsync(() => archive.AddFileAsync(key, content.ContentType, stream, cancellationToken));
            return length;
        }

        await using var temp = tempFiles.Create();
        await stream.CopyToAsync(temp, cancellationToken);
        temp.Position = 0;
        await AddAsync(() => archive.AddFileAsync(key, content.ContentType, temp, cancellationToken));
        return temp.Length;
    }

    // The archive refuses a name or content type it couldn't read back before it returns its task, with a message of its
    // own that is safe to show. Those are made IOException so the run records them. What fails later, while the content is
    // read, comes out of the task as it is.
    private static Task AddAsync(Func<Task> add)
    {
        Task added;
        try
        {
            added = add();
        }
        catch (ArgumentException exception)
        {
            throw new IOException(exception.Message);
        }

        return added;
    }
}
