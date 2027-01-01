using ShipLean.Backups.Cli;
using System.Formats.Tar;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// A small app as an outside developer writes it: a host, SQLite, a data protection key folder, files on disk and a local
// folder as the backup destination. Only the package's public registration and commands are used.
public sealed class NotesApp : IAsyncDisposable
{
    public const string Temp = "NOTES_BACKUP_TEMP";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private static readonly BackupsOptions Options = new("notes", "Notes", "NOTES_BACKUP_");

    private readonly IHost _host;

    private NotesApp(IHost host, NotesFolders folders, string temp) => (_host, Folders, TempFolder) = (host, folders, temp);

    public NotesFolders Folders { get; }
    public string TempFolder { get; }
    public NotesDatabase Database => Service<NotesDatabase>();
    public NotesSettings Settings => Service<NotesSettings>();
    public NotesFiles Files => (NotesFiles)Service<IBackupFileSource>();

    // Files travel inside the run's one archive.
    public static BackupFileRules InArchive { get; } = new(FileCopyMode.InRunArchive);

    // One versioned object for each file, and old generations are kept.
    public static BackupFileRules PerFile { get; } =
        new(FileCopyMode.OneObjectPerFile, versioned: true, newPassphrase: NewPassphraseRule.KeepOldCopies);

    public static async Task<NotesApp> StartAsync(string root, string destination, BackupFileRules rules, bool writeAheadLog = true)
    {
        var folders = new NotesFolders(Path.Combine(root, "data"));
        var temp = Path.Combine(root, "temp");
        Directory.CreateDirectory(folders.Files);
        Directory.CreateDirectory(temp);
        var database = new NotesDatabase(folders.Database);
        await database.CreateAsync(writeAheadLog);

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection([new(Temp, temp)]);
        builder.Services.AddLogging();
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(folders.Keys)).SetApplicationName("notes");
        builder.Services.AddSingleton(database).AddSingleton(folders).AddSingleton(rules).AddSingleton<NotesSettings>()
            .AddSingleton<FinishedRuns>();
        builder.Services.AddBackups(Options)
            .UseSqlite(_ => database.ConnectionString, new SqliteCopyOptions { ExcludeRowsOf = ["sessions"] })
            .UseInProcessRuns<NotesRunStore>()
            .UseConfigReader<NotesConfigReader>()
            .UseFiles<NotesFiles>()
            .AddObserver<NotesObserver>()
            .AddFolder(_ => new BackupFolder("keys", folders.Keys));
        var host = builder.Build();
        await host.StartAsync();

        var app = new NotesApp(host, folders, temp);
        app.Settings.Save(destination);
        return app;
    }

    public T Service<T>()
        where T : notnull => _host.Services.GetRequiredService<T>();

    public string Protect(string value) => Service<IDataProtectionProvider>().CreateProtector("notes.secrets").Protect(value);

    public string Unprotect(string value) => Service<IDataProtectionProvider>().CreateProtector("notes.secrets").Unprotect(value);

    // "Back up now", then waits until the run is over and its lock is free again. Returns the run's row.
    public async Task<BackupRun> BackUpAsync()
    {
        using var limit = new CancellationTokenSource(Limit);
        var started = await Service<IBackupTrigger>().RequestAsync(BackupTriggerKind.Manual, "owner", null, limit.Token);
        started.Refusal.ShouldBeNull();
        var id = started.Run!.Id;
        await Service<FinishedRuns>().WaitAsync(id, limit.Token);
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        while (await Service<IBackupLock>().IsHeldAsync(limit.Token))
        {
            await poll.WaitForNextTickAsync(limit.Token);
        }

        var rows = await Service<IBackupRunStore>().RecentAsync(50, limit.Token);
        return rows.Single(row => row.Id == id);
    }

    public async Task<BackupRun> SucceedingBackUpAsync()
    {
        var run = await BackUpAsync();
        run.Error.ShouldBeNull();
        run.State.ShouldBe(BackupRunState.Succeeded);
        return run;
    }

    // What the app holds now: every listed key with its content type and bytes.
    public async Task<IReadOnlyDictionary<string, string>> FilesAsync()
    {
        var contents = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in await Database.QueryAsync("SELECT key, content_type FROM files"))
        {
            var cells = row.Split('|');
            contents[cells[0]] = Describe(cells[1], await File.ReadAllBytesAsync(Path.Combine(Folders.Files, cells[0])));
        }

        return contents;
    }

    public static string Describe(string contentType, byte[] content) =>
        $"{contentType}, {content.Length} bytes, {Convert.ToHexString(SHA256.HashData(content))}";

    // The app's command line, as "notes decrypt-backup ..." and "notes restore-blobs ..." run it.
    public static async Task<CliResult> RunCliAsync(string passphrase, RestoredFiles? target, params string[] args) =>
        await RunCliAsync(FileCopyMode.OneObjectPerFile, passphrase, target, args);

    public static async Task<CliResult> RunCliAsync(FileCopyMode filesMode, string passphrase, RestoredFiles? target, params string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new("NOTES_BACKUP_PASSPHRASE", passphrase)])
            .Build();
        var cli = new BackupCliOptions(
            Options, _ => target ?? throw new InvalidOperationException("No store."), "NOTES_FILES_*", filesMode);
        await using var output = new StringWriter();
        await using var error = new StringWriter();
        var exit = await BackupCli.RunAsync(args, TextReader.Null, output, error, configuration, cli);
        return new CliResult(exit, output.ToString(), error.ToString());
    }

    // decrypt-backup on a run's object, then the .tar unpacked into a folder.
    public static async Task<string> UnpackAsync(string destination, BackupRun run, string into, string passphrase = NotesSettings.FirstPassphrase)
    {
        Directory.CreateDirectory(into);
        var tar = Path.Combine(into, "backup.tar");
        var decrypted = await RunCliAsync(passphrase, null, "decrypt-backup", "--in", Path.Combine(destination, run.DatabaseObjectKey!), "--out", tar);
        decrypted.Error.ShouldBeEmpty();
        decrypted.ExitCode.ShouldBe(0);
        var unpacked = Path.Combine(into, "unpacked");
        Directory.CreateDirectory(unpacked);
        await TarFile.ExtractToDirectoryAsync(tar, unpacked, overwriteFiles: false);
        return unpacked;
    }

    // Stops the app and takes its disk away: the database, the keys and the files.
    public async Task LoseAsync()
    {
        await DisposeAsync();
        Directory.Delete(Folders.Data, recursive: true);
    }

    public async ValueTask DisposeAsync()
    {
        if (!Directory.Exists(Folders.Data))
        {
            return;
        }

        var database = Database;
        await _host.StopAsync();
        _host.Dispose();
        database.Close();
    }
}
