using System.Diagnostics;
using System.Runtime.Versioning;
using Npgsql;
using ShipLean.Backups.Tests.Support;

namespace ShipLean.Backups.Tests.Database.Postgres;

// Real copies of real databases, restored with pg_restore.
[TestFixture]
public class PostgresServerCopyTests
{
    [OneTimeSetUp]
    public void FindPgTools()
    {
        _ = TestServers.PgToolsPath;
    }

    [Test]
    public async Task Dump_WhenRestored_ShouldHaveSameRowCount()
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(source, "CREATE TABLE item (id int); INSERT INTO item SELECT generate_series(1, 500)");

        var restored = await CopyAndRestoreAsync(PostgresCopies.Database(source));

        (await CountAsync(restored, "SELECT count(*) FROM item")).ShouldBe(500);
    }

    // A real refused login.
    [Test]
    public async Task Dump_WhenRoleMissing_ShouldThrowWithoutPassword()
    {
        const string password = "distinct-secret-7c1e4d";
        var database = PostgresCopies.Database(await WithUnknownRoleAsync(password));

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(
            () => PostgresCopies.WithinAsync(database.CopyAsync(new MemoryStream(), CancellationToken.None)));

        thrown.Message.ShouldContain("pg_dump:");
        thrown.ToString().ShouldNotContain(password);
    }

    [Test]
    public async Task Copy_WhenTheExcludedTablesCannotBeChecked_ShouldHoldNoPassword()
    {
        const string password = "distinct-secret-5b2a9c";
        var database = PostgresCopies.Database(await WithUnknownRoleAsync(password), excluded: "public.item");

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(
            () => PostgresCopies.WithinAsync(database.CopyAsync(new MemoryStream(), CancellationToken.None)));

        thrown.Message.ShouldContain("could not be checked");
        thrown.Message.ShouldContain("PostgresException 28");
        thrown.ToString().ShouldNotContain(password);
    }

    // Each excluded name, read as a pattern, would also match or miss: capitals, a wildcard, a quote, a space.
    [Test]
    public async Task Copy_WhenRowsExcluded_ShouldKeepTheTableAndDropItsRows()
    {
        var source = await TestServers.NewDatabaseAsync();
        string[] tables =
        [
            "public.\"Audit\"", "public.audit", "public.\"log*\"", "public.logs", "public.\"odd\"\"?(x)|$\\\"",
            "\"My Schema\".session", "public.session",
        ];
        await RunSqlAsync(source, "CREATE SCHEMA \"My Schema\"");
        foreach (var table in tables)
        {
            await RunSqlAsync(source, $"CREATE TABLE {table} (id int); INSERT INTO {table} VALUES (1), (2)");
        }

        var restored = await CopyAndRestoreAsync(
            PostgresCopies.Database(source, null, "public.Audit", "public.log*", "public.odd\"?(x)|$\\", "My Schema.session"));

        var rows = new List<long>();
        foreach (var table in tables)
        {
            rows.Add(await CountAsync(restored, $"SELECT count(*) FROM {table}"));
        }

        rows.ShouldBe([0, 2, 0, 2, 0, 0, 2]);
    }

    [TestCase("public.missing")]
    [TestCase("public.Item")]
    [TestCase("public.ite*")]
    [TestCase("other.item")]
    public async Task Copy_WhenExcludedTableMissing_ShouldFailNamingIt(string excluded)
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(source, "CREATE TABLE item (id int)");

        var message = await RefusalAsync(source, "public.item", excluded);

        message.ShouldBe($"The rows of '{excluded}' can't be left out: there is no table of that name.");
    }

    [TestCase("public.a_view", "it is a view, not an ordinary table")]
    [TestCase("public.a_matview", "it is a materialized view, not an ordinary table")]
    [TestCase("public.a_partitioned", "it is a partitioned table, not an ordinary one. Name its partitions")]
    [TestCase("public.a_sequence", "it is a sequence, not a table")]
    public async Task Copy_WhenExcludedNameIsNoOrdinaryTable_ShouldSayWhatItIs(string excluded, string what)
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(
            source,
            "CREATE TABLE item (id int); CREATE VIEW a_view AS SELECT id FROM item; "
            + "CREATE MATERIALIZED VIEW a_matview AS SELECT id FROM item; "
            + "CREATE TABLE a_partitioned (id int) PARTITION BY RANGE (id); CREATE SEQUENCE a_sequence");

        var message = await RefusalAsync(source, excluded);

        message.ShouldBe($"The rows of '{excluded}' can't be left out: {what}.");
    }

    [TestCase("public.parent", new[] { "public.parent" }, "public.child")]
    [TestCase("public.child", new[] { "public.parent", "public.child" }, "public.grandchild")]
    public async Task Copy_WhenAnInheritingTableIsKept_ShouldFailNamingBoth(string named, string[] excluded, string kept)
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(
            source,
            "CREATE TABLE parent (id int); CREATE TABLE child () INHERITS (parent); CREATE TABLE grandchild () INHERITS (child)");

        var message = await RefusalAsync(source, excluded);

        message.ShouldBe($"The rows of '{named}' can't be left out: '{kept}' inherits from it and is not left out too.");
    }

    [Test]
    public async Task Copy_WhenEveryInheritingTableIsExcluded_ShouldDropAllTheRows()
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(
            source,
            "CREATE TABLE parent (id int); CREATE TABLE child () INHERITS (parent); "
            + "INSERT INTO parent VALUES (1); INSERT INTO child VALUES (2)");

        var restored = await CopyAndRestoreAsync(PostgresCopies.Database(source, null, "public.parent", "public.child"));

        (await CountAsync(restored, "SELECT count(*) FROM parent")).ShouldBe(0);
    }

    [TestCase("CREATE TABLE target (id int PRIMARY KEY)", "public.target")]
    [TestCase(
        "CREATE TABLE whole (id int PRIMARY KEY) PARTITION BY RANGE (id); CREATE TABLE target PARTITION OF whole FOR VALUES FROM (0) TO (10)",
        "public.target")]
    public async Task Copy_WhenAKeptTableReferencesAnExcludedOne_ShouldFailNamingBoth(string create, string excluded)
    {
        var source = await TestServers.NewDatabaseAsync();
        var referenced = create.Contains("whole", StringComparison.Ordinal) ? "whole" : "target";
        await RunSqlAsync(source, create);
        await RunSqlAsync(source, $"CREATE TABLE kept (target_id int REFERENCES {referenced} (id))");

        var message = await RefusalAsync(source, excluded);

        message.ShouldBe($"The rows of '{excluded}' can't be left out: 'public.kept' has a foreign key to it and is not left out too.");
    }

    // Keys that don't stop a restore: between excluded tables, from an excluded table to a kept one, and one that was
    // never validated.
    [Test]
    public async Task Copy_WhenForeignKeysDoNotStopARestore_ShouldRestoreCleanly()
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(
            source,
            "CREATE TABLE kept (id int PRIMARY KEY); INSERT INTO kept VALUES (1); "
            + "CREATE TABLE session (id int PRIMARY KEY, kept_id int REFERENCES kept); INSERT INTO session VALUES (2, 1); "
            + "CREATE TABLE step (session_id int REFERENCES session, parent int); INSERT INTO step VALUES (2, 2); "
            + "CREATE TABLE note (session_id int); INSERT INTO note VALUES (2); "
            + "ALTER TABLE note ADD FOREIGN KEY (session_id) REFERENCES session NOT VALID");

        var restored = await CopyAndRestoreAsync(PostgresCopies.Database(source, null, "public.session", "public.step"));

        (await CountAsync(restored, "SELECT count(*) FROM session")).ShouldBe(0);
        (await CountAsync(restored, "SELECT count(*) FROM step")).ShouldBe(0);
        (await CountAsync(restored, "SELECT count(*) FROM note")).ShouldBe(1);
        (await CountAsync(restored, "SELECT count(*) FROM pg_constraint WHERE contype = 'f'")).ShouldBe(3);
    }

    [Test]
    public async Task Copy_WhenTheDatabaseIsNotUtf8_ShouldStillDropTheExcludedRows()
    {
        var server = await TestServers.NewDatabaseAsync();
        var name = $"backups_test_latin1_{Guid.NewGuid():N}";
        await RunSqlAsync(server, $"CREATE DATABASE {name} ENCODING 'LATIN1' LC_COLLATE 'C' LC_CTYPE 'C' TEMPLATE template0");
        var source = new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
        await RunSqlAsync(source, "CREATE TABLE \"sécret\" (id int); INSERT INTO \"sécret\" VALUES (1), (2)");
        await RunSqlAsync(source, "CREATE TABLE kept (name text); INSERT INTO kept VALUES ('café')");

        var restored = await CopyAndRestoreAsync(PostgresCopies.Database(source, excluded: "public.sécret"));

        (await CountAsync(restored, "SELECT count(*) FROM \"sécret\"")).ShouldBe(0);
        (await CountAsync(restored, "SELECT count(*) FROM kept WHERE name = 'café'")).ShouldBe(1);
    }

    [Test]
    public async Task Copy_WhenRowsAreLeftOutOfASqlAsciiDatabase_ShouldNotFailOnItsBytes()
    {
        var server = await TestServers.NewDatabaseAsync();
        var name = $"backups_test_ascii_{Guid.NewGuid():N}";
        await RunSqlAsync(server, $"CREATE DATABASE {name} ENCODING 'SQL_ASCII' LC_COLLATE 'C' LC_CTYPE 'C' TEMPLATE template0");
        var source = new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
        await RunSqlAsync(source, "CREATE TABLE session (id int); INSERT INTO session VALUES (1), (2)");
        await RunSqlAsync(source, "CREATE TABLE kept (name text); INSERT INTO kept VALUES (E'caf\\351')");
        using var output = new MemoryStream();

        await PostgresCopies.WithinAsync(PostgresCopies.Database(source, excluded: "public.session").CopyAsync(output, CancellationToken.None));

        output.Length.ShouldBeGreaterThan(0);
    }

    [Test]
    public async Task Copy_WhenRowsAreLeftOutAndNoHostIsNamed_ShouldSaySo()
    {
        var message = await RefusalAsync("Database=app;Password=s3cret", "public.session");

        message.ShouldBe("The database connection string has to name a host when rows of tables are left out.");
    }

    // The stand-in holds pg_dump back until the table has another name. pg_dump still sees the name that was checked,
    // and can't lock a table of that name any more.
    [Test]
    [SupportedOSPlatform("linux")]
    public async Task Copy_WhenAnExcludedTableIsRenamedAfterTheCheck_ShouldFail()
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(source, "CREATE TABLE session (id int); INSERT INTO session VALUES (1)");
        var folder = Directory.CreateTempSubdirectory("backups-dumptest-").FullName;
        try
        {
            var go = Path.Combine(folder, "go");
            var script = Path.Combine(folder, "waiting-pg_dump");
            await File.WriteAllTextAsync(
                script, $"#!/bin/sh\necho started\nwhile [ ! -e '{go}' ]; do sleep 0.05; done\nexec pg_dump \"$@\"\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var output = new SignalingStream();
            var copy = PostgresCopies.Database(source, script, "public.session").CopyAsync(output, limit.Token);
            await PostgresCopies.WithinAsync(output.Written);

            await RunSqlAsync(source, "ALTER TABLE session RENAME TO renamed");
            await File.WriteAllTextAsync(go, "");

            var thrown = await Should.ThrowAsync<DatabaseCopyException>(() => copy);
            thrown.Message.ShouldContain("pg_dump:");
            thrown.Message.ShouldContain("session");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ShipLean leaves nothing out: its call gets no snapshot. The encoding is set only for a name outside ASCII.
    [TestCase(false, "--format=custom --no-owner --no-privileges --no-password|unset")]
    [TestCase(true, "--format=custom --no-owner --no-privileges --no-password --exclude-table-data=\"public\".\"item\" --snapshot=*|unset")]
    [SupportedOSPlatform("linux")]
    public async Task Copy_WhenRun_ShouldAddTheSnapshotOnlyToLeaveRowsOut(bool leaveOut, string expected)
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(source, "CREATE TABLE item (id int)");
        var folder = Directory.CreateTempSubdirectory("backups-dumptest-").FullName;
        try
        {
            var script = Path.Combine(folder, "echoing-pg_dump");
            await File.WriteAllTextAsync(script, "#!/bin/sh\nprintf '%s|%s' \"$*\" \"${PGCLIENTENCODING-unset}\"\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string[] excluded = leaveOut ? ["public.item"] : [];
            using var output = new SignalingStream();

            await PostgresCopies.WithinAsync(
                PostgresCopies.Database(source, script, excluded).CopyAsync(output, CancellationToken.None));

            System.Text.RegularExpressions.Regex
                .Replace(output.Text, "--snapshot=[0-9A-F-]+", "--snapshot=*", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1))
                .ShouldBe(expected);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestCase("item")]
    [TestCase("app.public.item")]
    [TestCase(".item")]
    [TestCase("public.")]
    [TestCase("")]
    public void UsePostgres_WhenAnExcludedNameIsNotSchemaDotTable_ShouldThrow(string excluded)
    {
        Should.Throw<ArgumentException>(() => PostgresCopies.Database("Host=db.example", excluded: excluded));
    }

    [Test]
    public async Task Copy_WhenSearchPathSet_ShouldStillCopyEverySchema()
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(source, "CREATE SCHEMA app; CREATE TABLE app.item (id int); INSERT INTO app.item VALUES (1)");
        await RunSqlAsync(source, "CREATE TABLE public.note (id int); INSERT INTO public.note VALUES (1), (2)");

        var restored = await CopyAndRestoreAsync(PostgresCopies.Database($"{source};Search Path=app"));

        (await CountAsync(restored, "SELECT count(*) FROM app.item")).ShouldBe(1);
        (await CountAsync(restored, "SELECT count(*) FROM public.note")).ShouldBe(2);
    }

    // Copies, expecting a refusal before anything is written, and returns its message.
    private static async Task<string> RefusalAsync(string connectionString, params string[] excluded)
    {
        using var output = new MemoryStream();
        var database = PostgresCopies.Database(connectionString, null, excluded);

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(
            () => PostgresCopies.WithinAsync(database.CopyAsync(output, CancellationToken.None)));

        output.Length.ShouldBe(0);
        return thrown.Message;
    }

    private static async Task<string> WithUnknownRoleAsync(string password)
    {
        var real = new NpgsqlConnectionStringBuilder(await TestServers.NewDatabaseAsync());
        return $"Host={real.Host};Port={real.Port};Database={real.Database};Username=no_such_role_{Guid.NewGuid():N};Password={password}";
    }

    // Copies into memory and restores that into a new database, which it returns.
    private static async Task<string> CopyAndRestoreAsync(IBackupDatabase database)
    {
        using var dump = new MemoryStream();
        await PostgresCopies.WithinAsync(database.CopyAsync(dump, CancellationToken.None));
        dump.CanWrite.ShouldBeTrue();

        var target = await TestServers.NewDatabaseAsync();
        var builder = new NpgsqlConnectionStringBuilder(target);
        var start = new ProcessStartInfo("pg_restore") { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("--no-owner");
        start.ArgumentList.Add("--exit-on-error");
        start.ArgumentList.Add("--dbname=" + builder.Database);
        start.Environment["PGHOST"] = builder.Host;
        start.Environment["PGPORT"] = builder.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["PGUSER"] = builder.Username;
        start.Environment["PGPASSWORD"] = builder.Password;
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.BaseStream.WriteAsync(dump.ToArray());
        process.StandardInput.Close();
        await PostgresCopies.WithinAsync(process.WaitForExitAsync());
        process.ExitCode.ShouldBe(0, await errors);
        return target;
    }

    private static async Task RunSqlAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
