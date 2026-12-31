using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ShipLean.Backups.Destinations.Folder;

// A backup destination in a folder, such as a mounted share. An object is the file at root/key, so it can be copied back
// by hand. It behaves like a bucket, apart from what a file system can't hold, each of which is a
// BackupDestinationException on write: a key that is also the folder of another ("a" and "a/b"), keys that differ only in
// case where the file system ignores case, a name longer than the file system takes, and a name ending in ".partial".
//
// The root is never created, so a mount that is gone fails instead of filling the local disk. A share that unmounts and
// leaves its empty mount point behind looks like an empty folder: point the destination at a folder inside the share.
// A symbolic link that is below the root when a call starts is refused. One swapped in while the call runs is followed, so
// only the app may be able to write to the folder, on the share's side too.
// An object is written beside its name, flushed and renamed over it, so it is whole or not there; what a crash leaves
// behind is removed a day later.
public sealed partial class FolderBackupDestination : IBackupDestination
{
    private const string PartialSuffix = ".partial";

    // Keeps a partial file's name within the 255 bytes most file systems take, whatever the object's name is.
    private const int MaxPartialStemBytes = 200;

    private const UnixFileMode OwnerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerFolder = OwnerFile | UnixFileMode.UserExecute;

    // Long enough that no write still going on is this old, whatever the share's clock says.
    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromDays(1);

    // Hidden and dot files are entries too, and a folder that can't be read is an error, never an empty one.
    private static readonly EnumerationOptions AllEntries = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    private readonly string _root;
    private readonly BackupsOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, bool> _swept = new(StringComparer.Ordinal);

    // The two reads of the disk whose answers a share that goes or comes back changes. They are fields so that the tests
    // can move files at exactly those moments.
    private readonly Func<string, FileAttributes> _attributesOf = File.GetAttributes;
    private readonly Func<DirectoryInfo, FileSystemInfo[]> _entriesOf = folder => folder.EnumerateFileSystemInfos("*", AllEntries).ToArray();

    public FolderBackupDestination(FolderDestinationConfig config, BackupsOptions options, TimeProvider timeProvider)
    {
        if (!Path.IsPathFullyQualified(config.Path))
        {
            throw new BackupDestinationException($"The backup folder '{config.Path}' is not an absolute path.");
        }

        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.Path));
        _options = options;
        _timeProvider = timeProvider;
    }

    public Task PutAsync(string key, Stream content, CancellationToken cancellationToken)
        => Guard(BackupProbeResult.WriteStep, async () =>
        {
            await WriteAsync(key, content, cancellationToken);
            return true;
        }, cancellationToken);

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
        => Guard(BackupProbeResult.ReadStep, () => Task.FromResult(Find(key, BackupProbeResult.ReadStep) is not null), cancellationToken);

    // Folders are left, empty or not: another write may be about to use one.
    public Task DeleteAsync(string key, CancellationToken cancellationToken)
        => Guard(BackupProbeResult.DeleteStep, () =>
        {
            if (Find(key, BackupProbeResult.DeleteStep) is { } path)
            {
                At(BackupProbeResult.DeleteStep, path, () =>
                {
                    File.Delete(path);
                    return true;
                });
            }

            return Task.FromResult(true);
        }, cancellationToken);

    // The whole list is read before its first object is given out, so part of it is never passed off as all of it.
    public async IAsyncEnumerable<BackupObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var found = await Guard("list", () => Task.FromResult(Gather(prefix, cancellationToken)), cancellationToken);
        foreach (var item in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    public async Task<BackupProbeResult> ProbeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = $".{_options.Product}-probe-{Guid.NewGuid():N}";
        var path = Path.Join(_root, key);
        var payload = Encoding.UTF8.GetBytes(key);
        var step = BackupProbeResult.WriteStep;
        var removed = false;
        try
        {
            await WriteAsync(key, new MemoryStream(payload), cancellationToken);

            step = BackupProbeResult.ReadStep;
            if (!(await File.ReadAllBytesAsync(path, cancellationToken)).AsSpan().SequenceEqual(payload))
            {
                return new BackupProbeResult(false, step, $"Folder read in '{_root}' returned different bytes than were written.");
            }

            step = BackupProbeResult.DeleteStep;
            File.Delete(path);
            removed = true;
            return new BackupProbeResult(true, null, $"Wrote, read and deleted a test file in '{_root}'.");
        }
        catch (BackupDestinationException e)
        {
            return new BackupProbeResult(false, step, e.Message);
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            return new BackupProbeResult(false, step, Describe(step, e));
        }
        finally
        {
            if (!removed)
            {
                DeleteQuietly(path);
            }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        var step = BackupProbeResult.WriteStep;
        var segments = Segments(key, step);
        var name = segments[^1];
        if (name.EndsWith(PartialSuffix, StringComparison.Ordinal))
        {
            throw Refused(step, $"'{key}' ends in {PartialSuffix}, which marks a file that is not whole");
        }

        var folder = CreateFolders(key, segments);
        var target = Path.Join(folder, name);
        var there = Look(folder, name, step);
        if (there is FolderEntry.Folder or FolderEntry.OtherCase)
        {
            throw Refused(step, InTheWay(key, there));
        }

        SweepOnce(folder);
        var partial = Path.Join(folder, PartialName(name));
        var renamed = false;
        RequireRoot(step);
        try
        {
            var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows())
            {
                file.UnixCreateMode = OwnerFile;
            }

            await using (var output = At(step, target, () => new FileStream(partial, file)))
            {
                await content.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);

                // To the disk, not only to the operating system: there is no async call that does this.
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, target, overwrite: true);
            renamed = true;
        }
        finally
        {
            if (!renamed)
            {
                DeleteQuietly(partial);
            }
        }
    }

    // One level at a time, each only while the root is there, so a mount that goes away is not rebuilt on the local disk.
    private string CreateFolders(string key, IReadOnlyList<string> segments)
    {
        var step = BackupProbeResult.WriteStep;
        RequireRoot(step);
        var folder = _root;
        foreach (var segment in segments.Take(segments.Count - 1))
        {
            var there = LookBelow(folder, segment, step);
            var path = Path.Join(folder, segment);
            if (there is FolderEntry.File or FolderEntry.OtherCase)
            {
                throw Refused(step, InTheWay(key, there));
            }

            if (there == FolderEntry.Missing)
            {
                At(step, path, () => CreateFolder(path));
            }

            folder = path;
        }

        return folder;
    }

    // The path of the object at key, or null when it is certain that there is none.
    private string? Find(string key, string step)
    {
        var segments = Segments(key, step);
        RequireRoot(step);
        var folder = _root;
        foreach (var segment in segments[..^1])
        {
            if (LookBelow(folder, segment, step) != FolderEntry.Folder)
            {
                return null;
            }

            folder = Path.Join(folder, segment);
        }

        var name = segments[^1];
        return !name.EndsWith(PartialSuffix, StringComparison.Ordinal) && LookBelow(folder, name, step) == FolderEntry.File
            ? Path.Join(folder, name)
            : null;
    }

    // As Look, but "not there" counts only while the folder that was looked in is still a folder: a share that went away
    // would make everything below it look missing. It may be back by then, so the name is looked at once more.
    private FolderEntry LookBelow(string folder, string name, string step)
    {
        var there = Look(folder, name, step);
        if (there != FolderEntry.Missing)
        {
            return there;
        }

        RequireRoot(step);
        if (!string.Equals(folder, _root, StringComparison.Ordinal) && AttributesOf(folder)?.HasFlag(FileAttributes.Directory) != true)
        {
            throw Refused(step, $"'{Relative(folder)}' went away: the folder may not be mounted");
        }

        return Look(folder, name, step);
    }

    private List<BackupObject> Gather(string prefix, CancellationToken cancellationToken)
    {
        // The last part is only text to match; the ones before it are folders to go into.
        var parts = prefix.Split('/');
        var folders = parts[..^1];
        if (prefix.Contains('\\', StringComparison.Ordinal) || prefix.Contains('\0', StringComparison.Ordinal)
            || folders.Any(part => part is "" or "." or ".." || !IsText(part)))
        {
            throw Refused("list", $"'{prefix}' is not the start of a key");
        }

        RequireRoot("list");
        var found = new List<BackupObject>();
        var folder = _root;
        foreach (var part in folders)
        {
            if (LookBelow(folder, part, "list") != FolderEntry.Folder)
            {
                return found;
            }

            folder = Path.Join(folder, part);
        }

        var path = string.Concat(folders.Select(part => part + "/"));
        Collect(new DirectoryInfo(folder), path, prefix, found, cancellationToken);
        RequireRoot("list");
        return found;
    }

    private void Collect(DirectoryInfo folder, string path, string prefix, List<BackupObject> found, CancellationToken cancellationToken)
    {
        var entries = At("list", folder.FullName, () => _entriesOf(folder));
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = path + entry.Name;
            var inside = key + "/";
            var mayHoldMatches = inside.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(inside, StringComparison.Ordinal);
            var matches = key.StartsWith(prefix, StringComparison.Ordinal);
            var partial = entry is FileInfo && entry.Name.EndsWith(PartialSuffix, StringComparison.Ordinal);

            // Not entry.Attributes: for an entry that is gone it has every flag set, the one for a link too.
            var attributes = At("list", entry.FullName, () => AttributesOf(entry.FullName));

            // A write renames its partial file away, and leaving one out never shortens the list. For any other entry, the
            // share may have gone and come back since, so it is looked at once more.
            if (attributes is null && !partial)
            {
                RequireStillThere(folder, entry, entries);
                attributes = At("list", entry.FullName, () => AttributesOf(entry.FullName));
            }

            if (attributes is not { } flags)
            {
                continue;
            }

            if (flags.HasFlag(FileAttributes.ReparsePoint))
            {
                if (matches || mayHoldMatches)
                {
                    throw Refused("list", $"'{key}' is a symbolic link");
                }
            }
            else if (flags.HasFlag(FileAttributes.Directory))
            {
                if (mayHoldMatches)
                {
                    Collect(new DirectoryInfo(entry.FullName), inside, prefix, found, cancellationToken);
                }
            }
            else if (entry is DirectoryInfo)
            {
                throw Refused("list", $"'{key}' was a folder and is now a file: the folder may not be mounted");
            }
            else if (partial)
            {
                SweepQuietly((FileInfo)entry);
            }
            else if (matches && BackupFileKey.IsValid(key))
            {
                var size = SizeOf(entry.FullName);
                if (size is null)
                {
                    RequireStillThere(folder, entry, entries);
                    size = SizeOf(entry.FullName);
                }

                if (size is { } bytes)
                {
                    found.Add(new BackupObject(key, bytes));
                }
            }
        }
    }

    // Called for an entry that went away during a list. A deleted file is left out. A folder that is gone, or a share
    // that unmounted, fails the list: a shorter list would have the file copier delete what it no longer sees. Folders
    // are never deleted here, so a subfolder that is still there is the same one. The root is still there after an
    // unmount, as the mount point, so it takes something else that was listed in it to still be there.
    private void RequireStillThere(DirectoryInfo folder, FileSystemInfo gone, IReadOnlyList<FileSystemInfo> entries)
    {
        var there = string.Equals(folder.FullName, _root, StringComparison.Ordinal)
            ? entries.Any(other => AttributesOf(other.FullName) is not null)
            : AttributesOf(folder.FullName)?.HasFlag(FileAttributes.Directory) == true;
        if (gone is DirectoryInfo || !there)
        {
            throw Refused("list", $"'{Relative(gone.FullName)}' went away while it was listed: the folder may not be mounted");
        }
    }

    // Null when there is no file at the path. It asks now: what the enumeration knows of a file may be from a moment when
    // the share was away.
    private static long? SizeOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private string Relative(string path) => Path.GetRelativePath(_root, path);

    // Says which part of the folder may not be used: the folder's own name is not enough to find it.
    private T At<T>(string step, string path, Func<T> call)
    {
        try
        {
            return call();
        }
        catch (UnauthorizedAccessException)
        {
            throw Refused(step, $"no permission for '{Relative(path)}' ({nameof(UnauthorizedAccessException)})");
        }
    }

    // Throws for a link, and for anything that keeps the answer from being known, such as a permission or an I/O error.
    private FolderEntry Look(string folder, string name, string step)
    {
        var path = Path.Join(folder, name);
        if (At(step, path, () => AttributesOf(path)) is not { } attributes)
        {
            return FolderEntry.Missing;
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw Refused(step, $"'{Relative(path)}' is a symbolic link");
        }

        // Only a file system that ignores case also finds the name in the other case, unless both names are really there.
        // There, only reading the folder tells which case is stored, so an exists, a delete or a replace of a stored key
        // costs a read of each folder on its way. Nothing is remembered between calls: others write here too.
        var otherCase = name.ToUpperInvariant();
        if (string.Equals(otherCase, name, StringComparison.Ordinal))
        {
            otherCase = name.ToLowerInvariant();
        }

        if (!string.Equals(otherCase, name, StringComparison.Ordinal)
            && AttributesOf(Path.Join(folder, otherCase)) is not null
            && !At(step, folder, () => new DirectoryInfo(folder).EnumerateFileSystemInfos("*", AllEntries)
                .Any(e => string.Equals(e.Name, name, StringComparison.Ordinal))))
        {
            return FolderEntry.OtherCase;
        }

        return attributes.HasFlag(FileAttributes.Directory) ? FolderEntry.Folder : FolderEntry.File;
    }

    // Null only when nothing is there. File.Exists would also say so when it isn't allowed to look.
    private FileAttributes? AttributesOf(string path)
    {
        try
        {
            return _attributesOf(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    // The root may itself be a link to the folder: one that leads nowhere is a folder that isn't there.
    private void RequireRoot(string step)
    {
        var attributes = AttributesOf(_root);
        if (attributes?.HasFlag(FileAttributes.ReparsePoint) == true)
        {
            var target = Directory.ResolveLinkTarget(_root, returnFinalTarget: true);
            attributes = target is null ? null : AttributesOf(target.FullName);
        }

        if (attributes?.HasFlag(FileAttributes.Directory) != true)
        {
            throw new BackupDestinationException($"Folder {step} failed: the folder '{_root}' doesn't exist and may not be mounted.");
        }
    }

    private static DirectoryInfo CreateFolder(string path)
        => OperatingSystem.IsWindows() ? Directory.CreateDirectory(path) : Directory.CreateDirectory(path, OwnerFolder);

    private void SweepOnce(string folder)
    {
        if (!_swept.TryAdd(folder, true))
        {
            return;
        }

        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*" + PartialSuffix, AllEntries))
            {
                SweepQuietly(file);
            }
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            // Tidying up: the write that follows reports what is wrong with the folder.
        }
    }

    // Removes a partial file of ours that a write which never finished left behind.
    private void SweepQuietly(FileInfo file)
    {
        try
        {
            if (!OurPartialName().IsMatch(file.Name) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || file.LastWriteTimeUtc > _timeProvider.GetUtcNow().UtcDateTime - AbandonedAfter)
            {
                return;
            }

            // A writer holds its file unshared, so opening it fails while one still has it.
            using (new FileStream(file.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                // Deleted on close, which is also what Windows allows for a file held unshared.
            }
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            // Left for a later run.
        }
    }

    // Best effort: what is being reported is the failure or cancellation that left the file.
    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            // A partial file is swept up later, and is never listed.
        }
    }

    private static string PartialName(string name)
    {
        var stem = name;
        while (Encoding.UTF8.GetByteCount(stem) > MaxPartialStemBytes)
        {
            stem = stem[..^(char.IsLowSurrogate(stem[^1]) ? 2 : 1)];
        }

        return $"{stem}.{Guid.NewGuid():N}{PartialSuffix}";
    }

    private string[] Segments(string key, string step)
        => BackupFileKey.IsValid(key) && IsText(key) ? key.Split('/') : throw Refused(step, $"'{key}' is not a valid key");

    // Half a surrogate pair is written to the disk as the replacement character, so two such keys would share a file.
    private static bool IsText(string key)
    {
        var rest = key.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out _, out var used) != OperationStatus.Done)
            {
                return false;
            }

            rest = rest[used..];
        }

        return true;
    }

    private static string InTheWay(string key, FolderEntry there) => there switch
    {
        FolderEntry.Folder => $"a folder is where '{key}' would be: a key can't also be the folder of another",
        FolderEntry.File => $"a file is where a folder of '{key}' would be: a key can't also be the folder of another",
        _ => $"'{key}' differs only in case from what is there, and this file system doesn't tell them apart",
    };

    private BackupDestinationException Refused(string step, string reason) => new($"Folder {step} in '{_root}' failed: {reason}.");

    private async Task<T> Guard<T>(string step, Func<Task<T>> call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await call();
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            throw new BackupDestinationException(Describe(step, e));
        }
    }

    private static bool IsFileFailure(Exception e) => e is IOException or UnauthorizedAccessException;

    // The exception is not kept as the inner one, nor its text repeated: the content being written is read inside the same
    // call, and what its stream says is unknown. Its type and, on Unix, the system's words for its error number say enough.
    private string Describe(string step, Exception e)
    {
        var reason = e switch
        {
            FileNotFoundException or DirectoryNotFoundException => $"{e.GetType().Name}: what was in use went away, so the folder may not be mounted",
            IOException when !OperatingSystem.IsWindows() && e.HResult > 0 => $"{e.GetType().Name}: {Marshal.GetPInvokeErrorMessage(e.HResult)}",
            _ => e.GetType().Name,
        };
        return $"Folder {step} in '{_root}' failed ({reason}).";
    }

    [GeneratedRegex(@"\.[0-9a-f]{32}\.partial\z", RegexOptions.None, 1000)]
    private static partial Regex OurPartialName();
}
