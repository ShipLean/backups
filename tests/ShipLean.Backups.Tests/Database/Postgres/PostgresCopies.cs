using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ShipLean.Backups.Tests.Database.Postgres;

// What the Postgres copy tests share.
internal static class PostgresCopies
{
    public const string BinaryKey = "MYAPP_BACKUP_PG_DUMP";

    public static BackupsOptions Options() => new("my-app", "My App", "MYAPP_BACKUP_");

    // The copy as an app gets it: through registration.
    public static IBackupDatabase Database(string connectionString, string? binary = null, params string[] excluded)
    {
        var settings = new Dictionary<string, string?> { [BinaryKey] = binary };
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddBackups(Options()).UsePostgres(_ => connectionString, new PostgresCopyOptions { ExcludeRowsOf = excluded });
        var provider = new DefaultServiceProviderFactory().CreateServiceProvider(services);
        return provider.GetRequiredService<IBackupDatabase>();
    }

    // Fails instead of hanging when a copy never ends.
    public static async Task WithinAsync(Task task)
    {
        using var stop = new CancellationTokenSource();
        var limit = Task.Delay(TimeSpan.FromSeconds(60), stop.Token);
        if (await Task.WhenAny(task, limit) == limit)
        {
            throw new TimeoutException("It did not end within 60 s.");
        }

        await stop.CancelAsync();
        await task;
    }

    // A killed process may stay a zombie until its parent reaps it; that counts as gone.
    public static bool IsGone(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[(stat.LastIndexOf(')') + 2)..].StartsWith('Z');
        }
        catch (IOException)
        {
            return true;
        }
    }
}
