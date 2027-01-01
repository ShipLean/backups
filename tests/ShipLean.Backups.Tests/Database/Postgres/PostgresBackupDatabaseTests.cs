using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;

namespace ShipLean.Backups.Tests.Database.Postgres;

// The pg_dump process the copy starts, with scripts standing in for pg_dump. No server is needed.
[TestFixture]
[SupportedOSPlatform("linux")]
public class PostgresBackupDatabaseTests
{
    private const string Secret = "s3cret-pw-9f2";
    private const string ConnectionOnly = "Host=db.example;Port=5433;Database=app;Username=app;Password=" + Secret;

    private readonly List<string> _folders = [];

    [TearDown]
    public void RemoveFolders()
    {
        foreach (var folder in _folders)
        {
            Directory.Delete(folder, recursive: true);
        }

        _folders.Clear();
    }

    // A stand-in pg_dump fails the way a refused password does and echoes the password it was given, as libpq can in a
    // conninfo error: the copy must scrub it, and keep only the pg_dump: lines.
    [Test]
    public async Task Dump_WhenPasswordWrong_ShouldThrowWithoutPassword()
    {
        var script = await ScriptAsync(
            "echo \"detail that is not a pg_dump line: $PGPASSWORD\" >&2\n"
            + "echo \"pg_dump: error: connection to server failed: password authentication failed (password $PGPASSWORD)\" >&2\n"
            + "exit 1\n");
        var database = PostgresCopies.Database(ConnectionOnly, script);

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(
            () => PostgresCopies.WithinAsync(database.CopyAsync(new MemoryStream(), CancellationToken.None)));

        thrown.Message.ShouldContain("pg_dump: error: connection to server failed: password authentication failed");
        thrown.Message.ShouldContain("exit code 1");
        thrown.Message.ShouldNotContain(Secret);
        thrown.Message.ShouldNotContain("not a pg_dump line");
    }

    [Test]
    public async Task Copy_WhenItFails_ShouldHoldNoPassword()
    {
        const string connection = "Host=db.example;Database=app;Username=app;Password='s3cret;pw-''9f2'";
        const string password = "s3cret;pw-'9f2";
        var script = await ScriptAsync(
            "cat >&2 <<'END'\n"
            + $"pg_dump: error: invalid connection string: {connection}\n"
            + "END\n"
            + "echo \"pg_dump: error: password $PGPASSWORD refused\" >&2\n"
            + "exit 1\n");
        var database = PostgresCopies.Database(connection, script);

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(
            () => PostgresCopies.WithinAsync(database.CopyAsync(new MemoryStream(), CancellationToken.None)));

        thrown.Message.ShouldContain("invalid connection string: ***");
        thrown.Message.ShouldContain("password *** refused");
        thrown.ToString().ShouldNotContain(password);
        thrown.ToString().ShouldNotContain("s3cret;pw-''9f2");
    }

    [Test]
    public async Task Copy_WhenTheConnectionStringCannotBeRead_ShouldHoldNoPassword()
    {
        var database = PostgresCopies.Database($"Host=db.example;No Such Setting=1;Password={Secret}");

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(() => database.CopyAsync(new MemoryStream(), CancellationToken.None));

        thrown.Message.ShouldBe("The database connection string cannot be read.");
        thrown.ToString().ShouldNotContain(Secret);
    }

    [Test]
    public async Task Copy_WhenTheConnectionStringIsEmpty_ShouldSaySo()
    {
        var database = PostgresCopies.Database(" ");

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(() => database.CopyAsync(new MemoryStream(), CancellationToken.None));

        thrown.Message.ShouldBe("The database connection string is not set.");
    }

    [Test]
    public async Task Copy_WhenRun_ShouldNameTheProductAndRemoveItsHomeFolder()
    {
        var script = await ScriptAsync("printf '%s\\n%s\\n' \"$PGAPPNAME\" \"$HOME\"\n");
        var database = PostgresCopies.Database(ConnectionOnly, script);
        using var output = new SignalingStream();

        await PostgresCopies.WithinAsync(database.CopyAsync(output, CancellationToken.None));

        var lines = output.Text.Split('\n');
        database.Extension.ShouldBe("dump");
        lines[0].ShouldBe("my-app-backup");
        Path.GetFileName(lines[1]).ShouldStartWith("my-app-pgdump-");
        Directory.Exists(lines[1]).ShouldBeFalse();
    }

    [Test]
    public void UsePostgres_WhenCalled_ShouldNotAskForTheConnectionStringYet()
    {
        var services = new ServiceCollection();
        var asked = 0;

        services.AddBackups(PostgresCopies.Options()).UsePostgres(_ => $"{++asked}");

        services.ShouldContain(service => service.ServiceType == typeof(IBackupDatabase));
        asked.ShouldBe(0);
    }

    [Test]
    public async Task Dump_WhenOutputFails_ShouldStopProcess()
    {
        var pidFile = Path.Combine(NewFolder(), "pid");
        var script = await ScriptAsync($"echo $$ > '{pidFile}'\nexec head -c 10485760 /dev/zero\n");
        var database = PostgresCopies.Database(ConnectionOnly, script);

        // Without the kill this hangs, so the wait is bounded.
        await Should.ThrowAsync<IOException>(
            () => PostgresCopies.WithinAsync(database.CopyAsync(new FailingStream(), CancellationToken.None)));

        var pid = int.Parse(await File.ReadAllTextAsync(pidFile));
        SpinWait.SpinUntil(() => PostgresCopies.IsGone(pid), TimeSpan.FromSeconds(10)).ShouldBeTrue($"process {pid} is still running");
    }

    [Test]
    public async Task Dump_WhenBinaryMissing_ShouldNameSetting()
    {
        var missing = Path.Combine(NewFolder(), "no-such-pg_dump");
        var database = PostgresCopies.Database(ConnectionOnly, missing);

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(
            () => PostgresCopies.WithinAsync(database.CopyAsync(new MemoryStream(), CancellationToken.None)));

        thrown.Message.ShouldBe(
            $"pg_dump could not be started from '{missing}'. Install the PostgreSQL client tools, at least as new as the server, "
            + "or set MYAPP_BACKUP_PG_DUMP to the path of pg_dump.");
    }

    [Test]
    public async Task Dump_WhenCancelled_ShouldKillProcess()
    {
        var script = await ScriptAsync("sleep 300 </dev/null >/dev/null 2>&1 &\necho \"$$ $!\"\nwait\n");
        var database = PostgresCopies.Database(ConnectionOnly, script);
        using var output = new SignalingStream();
        using var cancel = new CancellationTokenSource();

        var copy = database.CopyAsync(output, cancel.Token);
        await PostgresCopies.WithinAsync(output.Written);
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => PostgresCopies.WithinAsync(copy));
        var pids = output.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToList();
        pids.Count.ShouldBe(2);
        foreach (var pid in pids)
        {
            SpinWait.SpinUntil(() => PostgresCopies.IsGone(pid), TimeSpan.FromSeconds(10)).ShouldBeTrue($"process {pid} is still running");
        }
    }

    private async Task<string> ScriptAsync(string body)
    {
        var script = Path.Combine(NewFolder(), "stand-in-pg_dump");
        await File.WriteAllTextAsync(script, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private string NewFolder()
    {
        var folder = Directory.CreateTempSubdirectory("backups-dumptest-").FullName;
        _folders.Add(folder);
        return folder;
    }
}
