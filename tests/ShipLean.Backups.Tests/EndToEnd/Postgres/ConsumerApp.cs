using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// One process of the smallest app a consumer would write, wired up through the package's public registration only.
public sealed class ConsumerApp : IAsyncDisposable
{
    private readonly IHost _host;

    private ConsumerApp(IHost host, AppLog log) => (_host, Log) = (host, log);

    public static BackupsOptions Options { get; } = new("shiplean", "ShipLean", "SHIPLEAN_BACKUP_") { FilesName = "attachments" };

    public AppLog Log { get; }

    public IBackupTrigger Trigger => _host.Services.GetRequiredService<IBackupTrigger>();

    public IQueuedBackupRunStore Store => _host.Services.GetRequiredService<IQueuedBackupRunStore>();

    public RunSignal Runs => _host.Services.GetServices<IBackupObserver>().OfType<RunSignal>().Single();

    public FileGate Gate => _host.Services.GetRequiredService<FileGate>();

    public IReadOnlyList<Type> HostedServices => _host.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();

    public static Task<ConsumerApp> StartAsync(ConsumerDatabase database, AppRuns runs = AppRuns.InProcess, TimeProvider? clock = null) =>
        StartAsync<PostgresRunStore>(database, runs, clock);

    public static async Task<ConsumerApp> StartAsync<TStore>(
        ConsumerDatabase database, AppRuns runs, TimeProvider? clock, Action<BackupsBuilder>? add = null)
        where TStore : class, IQueuedBackupRunStore
    {
        _ = Support.TestServers.PgToolsPath;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        var log = new AppLog();
        builder.Logging.ClearProviders().AddProvider(log);
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }));
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(database.ConnectionString));
        builder.Services.AddSingleton(new AppFolder(database.FilesFolder));
        builder.Services.AddSingleton<FileGate>();
        if (clock is not null)
        {
            builder.Services.AddSingleton(clock);
        }

        var backups = builder.Services.AddBackups(Options)
            .UsePostgres(_ => database.ConnectionString, new PostgresCopyOptions { ExcludeRowsOf = ["public.session"] })
            .UseConfigReader<AppSettings>()
            .UseFiles<AppFiles>()
            .AddObserver<RunSignal>();
        add?.Invoke(backups);
        _ = runs switch
        {
            AppRuns.InProcess => backups.UseInProcessRuns<TStore>(),
            AppRuns.Web => backups.UseQueuedRuns<TStore>(runsJobs: false),
            _ => backups.UseQueuedRuns<TStore>(runsJobs: true),
        };

        var host = builder.Build();
        await host.StartAsync();
        return new ConsumerApp(host, log);
    }

    // "Back up now". The lock of the run before is released just after its observers are told, so Busy is asked again.
    public async Task<BackupRun> BackUpNowAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var again = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (true)
        {
            var result = await Trigger.RequestAsync(BackupTriggerKind.Manual, "alice", null, limit.Token);
            if (result.Run is { } run)
            {
                return run;
            }

            result.Refusal.ShouldBe(BackupRefusal.Busy);
            await again.WaitForNextTickAsync(limit.Token);
        }
    }

    // A backup from start to end, and the row it left.
    public async Task<BackupRun> BackUpAsync()
    {
        var run = await BackUpNowAsync();
        (await Runs.NextAsync()).RunId.ShouldBe(run.Id);
        return await RowAsync(run.Id);
    }

    public async Task<BackupRun> RowAsync(Guid id) => (await Store.RecentAsync(100, CancellationToken.None)).Single(r => r.Id == id);

    public async ValueTask DisposeAsync()
    {
        Gate.Release();
        await _host.StopAsync();
        _host.Dispose();
    }
}
