using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ShipLean.Backups.Testing.Copying;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Job;

// The job as an app registers it, over the doubles, with a temporary folder of its own.
internal sealed class JobHarness : IDisposable
{
    public const string Passphrase = "correct horse battery staple";
    public const string Prefix = "p/";

    public static readonly DateTimeOffset Start = new(2026, 10, 24, 14, 0, 0, TimeSpan.Zero);

    private ServiceProvider? _services;

    public JobHarness()
    {
        Destination = new JobDestination(Inner);
    }

    public BackupsOptions Options { get; init; } = new("my-app", "My App", "MYAPP_BACKUP_");

    public IBackupFileSource? Files { get; init; }

    public IReadOnlyList<BackupFolder> Folders { get; init; } = [];

    public bool RealCipher { get; init; }

    public bool RealDestinations { get; init; }

    public FakeTimeProvider Clock { get; } = new(Start);

    public InMemoryBackupRunStore Store { get; } = new();

    public InMemoryBackupLock Lock { get; } = new();

    public InMemoryBackupDestination Inner { get; } = new();

    public JobDestination Destination { get; }

    public JobDatabase Database { get; } = new();

    public RecordingBackupObserver Observer { get; } = new();

    public CapturedLogs Logs { get; } = new();

    public IList<IBackupObserver> FirstObservers { get; } = new List<IBackupObserver>();

    public DirectoryInfo Temp { get; } = Directory.CreateTempSubdirectory("backups-job-tests-");

    public Func<IBackupLease, IBackupLease> Leasing { get; set; } = lease => lease;

    public ServiceProvider Services => _services ??= Build();

    public IBackupCipher Cipher => Services.GetRequiredService<IBackupCipher>();

    public static BackupConfig Config(
        int keep = 14, bool files = false, int generation = 1, string prefix = Prefix, string provider = BackupDestinationConfig.S3Provider)
    {
        var destination = new BackupDestinationConfig(
            provider, new S3DestinationConfig("eu-west-1", null, "bucket", prefix, false, "key-id", "secret-key-value"));
        var passphrase = string.Create(CultureInfo.InvariantCulture, $"{Passphrase} {generation}");
        return new BackupConfig(true, destination, "0 2 * * *", keep, files, passphrase, generation, Start.AddHours(-1));
    }

    // As the coordinator would: takes the lock, adds the Running row, runs the job, gives the lock back.
    public async Task<BackupRun> RunAsync(
        BackupConfig config, CancellationToken cancellationToken = default, string? destinationId = null,
        BackupTriggerKind trigger = BackupTriggerKind.Manual, DateTimeOffset? startedAt = null)
    {
        var now = startedAt ?? Clock.GetUtcNow();
        var row = trigger == BackupTriggerKind.Scheduled ? BackupRuns.Scheduled(now, now) : BackupRuns.Running(now);
        row = row with { PassphraseGeneration = config.PassphraseGeneration, DestinationId = destinationId ?? BackupRuns.DestinationId };
        var job = Services.GetRequiredService<IBackupJob>();
        await using (var lease = (await Lock.TryTakeAsync(CancellationToken.None)).ShouldNotBeNull())
        {
            (await Store.TryAddRunningAsync(row, CancellationToken.None)).ShouldBeNull();
            await job.RunAsync(row, Leasing(lease), config, cancellationToken);
        }

        Clock.Advance(TimeSpan.FromMinutes(1));
        return Row(row.Id);
    }

    public BackupRun Row(Guid id) => Store.Rows.Single(r => r.Id == id);

    public async Task<IReadOnlyList<string>> KeysAsync(string under = "")
    {
        var keys = new List<string>();
        await foreach (var stored in Inner.ListAsync(under, CancellationToken.None))
        {
            keys.Add(stored.Key);
        }

        return keys;
    }

    public async Task<byte[]> DecryptAsync(string key, string passphrase)
    {
        using var plain = new MemoryStream();
        await Cipher.DecryptAsync(new MemoryStream(Inner.Read(key)), plain, passphrase, CancellationToken.None);
        return plain.ToArray();
    }

    // Every entry of a run's archive, its name as the reader gives it, as "name|content type|content".
    public async Task<IReadOnlyList<string>> ArchiveAsync(BackupRun run, BackupConfig config)
    {
        var plain = await DecryptAsync(run.DatabaseObjectKey!, config.Passphrase);
        var entries = new List<string>();
        await foreach (var entry in new BackupArchiveReader(new MemoryStream(plain)).ReadAsync())
        {
            using var reader = new StreamReader(entry.Content);
            entries.Add($"{entry.Name}|{entry.ContentType}|{await reader.ReadToEndAsync()}");
        }

        return entries;
    }

    public void Dispose()
    {
        _services?.Dispose();
        if (Directory.Exists(Temp.FullName))
        {
            Temp.Delete(recursive: true);
        }
    }

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
        services.AddMetrics();
        var builder = services.AddBackups(Options);
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"{Options.SettingsPrefix}TEMP"] = Temp.FullName })
            .Build());
        services.AddSingleton<IBackupDatabase>(Database);
        services.AddSingleton<IBackupRunStore>(Store);
        if (!RealDestinations)
        {
            services.AddSingleton<IBackupDestinationFactory>(new JobDestinationFactory(Destination));
        }

        if (!RealCipher)
        {
            services.AddSingleton<IBackupCipher, PassThroughBackupCipher>();
        }

        foreach (var folder in Folders)
        {
            builder.AddFolder(_ => folder);
        }

        if (Files is not null)
        {
            services.AddSingleton(Files);
        }

        foreach (var observer in FirstObservers)
        {
            services.AddSingleton(observer);
        }

        services.AddSingleton<IBackupObserver>(Observer);
        return services.BuildServiceProviderForTests();
    }
}
