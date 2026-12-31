using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using ShipLean.Backups.Rules;
using ShipLean.Backups.Tests.EndToEnd.Postgres;

namespace ShipLean.Backups.Tests.Registration;

// Every way to put the package together, checked by the container when the host is built.
[TestFixture]
public class FullRegistrationTests
{
    private const string Unused = "Host=localhost;Database=none;Username=none";

    private static readonly Type[] Parts =
    [
        typeof(IBackupCipher), typeof(IBackupDestinationFactory), typeof(IBackupDatabase), typeof(IBackupLock), typeof(IBackupFileCopier),
        typeof(IBackupJob), typeof(IBackupRunCoordinator), typeof(IBackupTrigger), typeof(IBackupCron), typeof(BackupSettingsRules),
        typeof(IBackupConfigReader), typeof(IBackupRunStore), typeof(IBackupFileSource),
    ];

    [TestCase(false, AppRuns.InProcess, 2)]
    [TestCase(false, AppRuns.Web, 0)]
    [TestCase(false, AppRuns.Worker, 3)]
    [TestCase(true, AppRuns.InProcess, 2)]
    [TestCase(true, AppRuns.Web, 0)]
    [TestCase(true, AppRuns.Worker, 3)]
    public void Registration_WhenEveryPartAdded_ShouldResolve(bool sqlite, AppRuns runs, int hosted)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }));
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(Unused));
        builder.Services.AddSingleton(new AppFolder("files"));
        builder.Services.AddSingleton<FileGate>();
        var backups = builder.Services.AddBackups(ConsumerApp.Options)
            .UseConfigReader<AppSettings>()
            .UseFiles<AppFiles>()
            .AddFolder(_ => new BackupFolder("keys", "keys"))
            .AddObserver<RunSignal>();
        _ = sqlite ? backups.UseSqlite(_ => "Data Source=none.db") : backups.UsePostgres(_ => Unused);
        _ = runs switch
        {
            AppRuns.InProcess => backups.UseInProcessRuns<PostgresRunStore>(),
            AppRuns.Web => backups.UseQueuedRuns<PostgresRunStore>(runsJobs: false),
            _ => backups.UseQueuedRuns<PostgresRunStore>(runsJobs: true),
        };

        using var host = builder.Build();
        var services = host.Services;

        Parts.Where(part => services.GetService(part) is null).ShouldBeEmpty();
        services.GetServices<IBackupDestinationProvider>().Select(p => p.Provider)
            .ShouldBe([BackupDestinationConfig.S3Provider, BackupDestinationConfig.FolderProvider], ignoreOrder: true);
        services.GetServices<IBackupObserver>().ShouldHaveSingleItem();
        services.GetServices<IHostedService>().Count(s => s.GetType().Assembly == typeof(IBackupTrigger).Assembly).ShouldBe(hosted);
        services.GetRequiredService<IBackupDatabase>().Extension.ShouldBe(sqlite ? "sqlite" : "dump");
        if (runs != AppRuns.InProcess)
        {
            services.GetRequiredService<IQueuedBackupRunStore>().ShouldBeSameAs(services.GetRequiredService<IBackupRunStore>());
        }
    }

    // Wave 0 left a class for each area to fill.
    [Test]
    public void Registration_WhenThePackageIsRead_ShouldHaveNoEmptyClassAndNothingLeftToDo()
    {
        var sources = Directory.EnumerateFiles(Package(), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToDictionary(path => Path.GetFileName(path), File.ReadAllText);
        var registrations = sources.Where(s => s.Key.EndsWith("Registration.cs", StringComparison.Ordinal)).ToList();

        registrations.Count.ShouldBeGreaterThanOrEqualTo(12);
        registrations.Where(s => !s.Value.Contains("Services.", StringComparison.Ordinal) && !s.Value.Contains("AddRunner(", StringComparison.Ordinal))
            .Select(s => s.Key).ShouldBeEmpty();
        sources.Where(s => s.Value.Contains("TODO:", StringComparison.Ordinal)).Select(s => s.Key).ShouldBeEmpty();
    }

    private static string Package([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "..", "src", "ShipLean.Backups"));
}
