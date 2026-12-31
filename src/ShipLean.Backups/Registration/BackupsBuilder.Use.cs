using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Registration;

namespace ShipLean.Backups;

// Everything an app registers here is a singleton.
public sealed partial class BackupsBuilder
{
    // The database is Postgres: it is copied with pg_dump, and an advisory lock keeps every instance to one run.
    public BackupsBuilder UsePostgres(Func<IServiceProvider, string> connectionString, PostgresCopyOptions? options = null)
    {
        PostgresRegistration.Use(this, connectionString, options);
        LockRegistration.UsePostgresLock(this, connectionString);
        return this;
    }

    // The database is SQLite: the app runs as one process, so the lock is in memory.
    public BackupsBuilder UseSqlite(Func<IServiceProvider, string> connectionString, SqliteCopyOptions? options = null)
    {
        SqliteRegistration.Use(this, connectionString, options);
        LockRegistration.UseInProcessLock(this);
        return this;
    }

    // A singleton. An app on EF Core takes a context factory, not a context.
    public BackupsBuilder UseConfigReader<T>()
        where T : class, IBackupConfigReader
    {
        Services.AddSingleton<IBackupConfigReader, T>();
        return this;
    }

    // Once for each folder. It is asked once; null leaves the folder out.
    public BackupsBuilder AddFolder(Func<IServiceProvider, BackupFolder?> folder)
    {
        Services.AddSingleton(provider => new BackupFolderSource(folder(provider)));
        return this;
    }

    // At most once. A singleton: an app on EF Core takes a context factory, not a context.
    public BackupsBuilder UseFiles<T>()
        where T : class, IBackupFileSource
    {
        Services.AddSingleton<IBackupFileSource, T>();
        return this;
    }

    // Any number. A singleton: an app on EF Core takes a context factory, not a context.
    public BackupsBuilder AddObserver<T>()
        where T : class, IBackupObserver
    {
        Services.AddSingleton<IBackupObserver, T>();
        return this;
    }

    // Runs start in the process that is asked. Call this or UseQueuedRuns, not both.
    // The store is a singleton: an app on EF Core takes a context factory, not a context.
    public BackupsBuilder UseInProcessRuns<TStore>()
        where TStore : class, IBackupRunStore
    {
        AddStore<TStore>();
        ScheduleRegistration.UseInProcessRuns(this);
        return this;
    }

    // A request is queued in the store, and the process where runsJobs is true runs it. Call this or UseInProcessRuns.
    // The store is a singleton: an app on EF Core takes a context factory, not a context.
    public BackupsBuilder UseQueuedRuns<TStore>(bool runsJobs)
        where TStore : class, IQueuedBackupRunStore
    {
        AddStore<TStore>();
        ScheduleRegistration.UseQueuedRuns(this, runsJobs);
        return this;
    }

    // One instance, seen through each store interface it has.
    private void AddStore<TStore>()
        where TStore : class, IBackupRunStore
    {
        Services.AddSingleton<TStore>();
        Services.AddSingleton<IBackupRunStore>(provider => provider.GetRequiredService<TStore>());
        if (typeof(IQueuedBackupRunStore).IsAssignableFrom(typeof(TStore)))
        {
            Services.AddSingleton(provider => (IQueuedBackupRunStore)provider.GetRequiredService<TStore>());
        }
    }
}
