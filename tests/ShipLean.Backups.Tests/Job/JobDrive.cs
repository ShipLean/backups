using Microsoft.Extensions.DependencyInjection;

namespace ShipLean.Backups.Tests.Job;

// A mounted folder that can go away, leaving the empty folder under it, and come back. The job reaches it through the
// real folder destination.
internal sealed class JobDrive : IDisposable
{
    private readonly DirectoryInfo _top = Directory.CreateTempSubdirectory("backups-job-drive-");

    public JobDrive(JobHarness job)
    {
        Directory.CreateDirectory(At);
        Directory.CreateDirectory(Under);
        Config = JobHarness.Config() with
        {
            Destination = new BackupDestinationConfig(BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig(At)),
        };
        job.Destination.Behind = job.Services.GetServices<IBackupDestinationProvider>()
            .Single(provider => provider.Provider == BackupDestinationConfig.FolderProvider)
            .Create(Config.Destination);
    }

    public BackupConfig Config { get; }

    public bool IsAway { get; private set; }

    private string At => Path.Combine(_top.FullName, "mounted");

    private string Under => Path.Combine(_top.FullName, "under");

    private string Drive => Path.Combine(_top.FullName, "drive");

    public void Away()
    {
        Directory.Move(At, Drive);
        Directory.Move(Under, At);
        IsAway = true;
    }

    public void Back()
    {
        Directory.Move(At, Under);
        Directory.Move(Drive, At);
        IsAway = false;
    }

    public IReadOnlyList<string> OnTheDrive() => Files(IsAway ? Drive : At);

    public IReadOnlyList<string> OnTheLocalDisk() => Files(IsAway ? At : Under);

    public void Dispose() => _top.Delete(recursive: true);

    private static List<string> Files(string folder) =>
        [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path))];
}
