using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace ShipLean.Backups;

// Temporary files for backup work (the encrypted dump before upload, a decrypted object before restore). Each one is
// in <SettingsPrefix>TEMP, or the system temp folder when that is unset, named <product>-backup-<guid>.tmp, readable
// and writable by its owner only on Unix, and deleted when the stream closes.
public sealed class BackupTempFiles(BackupsOptions options, IConfiguration configuration, TimeProvider clock)
{
    private static readonly TimeSpan OldAfter = TimeSpan.FromHours(24);

    // What SQLite may leave beside a database file.
    private static readonly string[] Sidecars = ["-journal", "-wal", "-shm"];

    public FileStream Create() => Open(FileShare.None);

    // For a tool that needs a path: an empty file that others may open, at the stream's Name. Disposing the stream
    // deletes it.
    public FileStream CreatePath() => Open(FileShare.ReadWrite | FileShare.Delete);

    // A killed process leaves its files behind, and one can hold a plain database. Deletes this product's own that were
    // last written over 24 hours ago, and nothing else.
    public void SweepOld()
    {
        var own = new Regex($@"^{options.Product}-backup-[0-9a-f]{{32}}\.tmp\z", RegexOptions.None, TimeSpan.FromSeconds(1));
        var before = clock.GetUtcNow().UtcDateTime - OldAfter;
        var folder = Folder();
        if (!Directory.Exists(folder))
        {
            return;
        }

        var old = Directory.EnumerateFiles(folder, $"{options.Product}-backup-*.tmp")
            .Where(path => own.IsMatch(Path.GetFileName(path)) && File.GetLastWriteTimeUtc(path) < before)
            .ToList();
        foreach (var path in old)
        {
            Delete(path);
        }
    }

    // The database file last: while it is there, the next sweep still finds what is beside it.
    private static void Delete(string path)
    {
        var stuck = Sidecars.Where(sidecar => !TryDelete(path + sidecar)).ToList();
        if (stuck.Count == 0)
        {
            TryDelete(path);
        }
    }

    // The system temp folder is shared: a file another user owns stays, and the rest are still swept.
    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string Folder()
    {
        var configured = configuration[$"{options.SettingsPrefix}TEMP"];
        return string.IsNullOrWhiteSpace(configured) ? Path.GetTempPath() : configured;
    }

    private FileStream Open(FileShare share)
    {
        var streamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = share,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        // A fresh random name, CreateNew and owner-only: safe in a shared temp folder.
        var name = $"{options.Product}-backup-{Guid.NewGuid():N}.tmp";
        return new FileStream(Path.Combine(Folder(), name), streamOptions);
    }
}
