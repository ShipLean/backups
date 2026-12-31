using System.Diagnostics;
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
    [TestCase("public.item_view")]
    public async Task Copy_WhenExcludedTableMissing_ShouldFailNamingIt(string excluded)
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(source, "CREATE TABLE item (id int); CREATE VIEW item_view AS SELECT id FROM item");
        var database = PostgresCopies.Database(source, null, "public.item", excluded);
        using var output = new MemoryStream();

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(
            () => PostgresCopies.WithinAsync(database.CopyAsync(output, CancellationToken.None)));

        thrown.Message.ShouldBe($"The rows of '{excluded}' can't be left out: there is no table of that name.");
        output.Length.ShouldBe(0);
    }

    [Test]
    public async Task Copy_WhenExcludedTableIsPartitioned_ShouldFail()
    {
        var source = await TestServers.NewDatabaseAsync();
        await RunSqlAsync(source, "CREATE TABLE event (id int) PARTITION BY RANGE (id)");
        var database = PostgresCopies.Database(source, excluded: "public.event");

        var thrown = await Should.ThrowAsync<DatabaseCopyException>(
            () => PostgresCopies.WithinAsync(database.CopyAsync(new MemoryStream(), CancellationToken.None)));

        thrown.Message.ShouldContain("'public.event' can't be left out: it is partitioned");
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
