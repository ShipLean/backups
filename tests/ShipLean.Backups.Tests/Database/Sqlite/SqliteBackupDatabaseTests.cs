using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace ShipLean.Backups.Tests.Database.Sqlite;

[TestFixture]
public class SqliteBackupDatabaseTests
{
    private const string Marker = "zzsecretmarker";
    private const string Kept = "keptvalue";
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private string root = "";
    private string temp = "";
    private string live = "";

    [OneTimeSetUp]
    public void LoadSqlite() => SQLitePCL.Batteries_V2.Init();

    [SetUp]
    public void SetUp()
    {
        root = Directory.CreateTempSubdirectory("sqlite-copy-").FullName;
        temp = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
        live = Path.Combine(root, "live.db");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, true);

    [Test]
    public async Task Copy_WhenAWriterHoldsATransaction_ShouldHoldOnlyCommittedRows()
    {
        using var writer = Open(live);
        Run(writer, "PRAGMA journal_mode=WAL; CREATE TABLE notes(t); INSERT INTO notes VALUES('committed'); BEGIN; INSERT INTO notes VALUES('open')");

        var copy = await CopyAsync();

        Rows(copy, "SELECT t FROM notes").ShouldBe(["committed"]);
        Run(writer, "COMMIT");
        Rows(live, "SELECT t FROM notes").ShouldBe(["committed", "open"]);
        Rows(live, "PRAGMA journal_mode").ShouldBe(["wal"]);
    }

    [TestCase("delete")]
    [TestCase("wal")]
    public async Task Copy_WhenTheLiveDatabaseIsClosed_ShouldLeaveNothingBesideIt(string journalMode)
    {
        using (var app = Open(live))
        {
            Run(app, $"PRAGMA journal_mode={journalMode}; CREATE TABLE notes(t); INSERT INTO notes VALUES('{Kept}')");
        }

        var before = await File.ReadAllBytesAsync(live);

        var copy = await CopyAsync();

        Rows(copy, "SELECT t FROM notes").ShouldBe([Kept]);
        Directory.GetFiles(root).Order().ShouldBe([copy, live]);
        (await File.ReadAllBytesAsync(live)).ShouldBe(before);
    }

    [Test]
    public async Task Copy_WhenRowsExcluded_ShouldLeaveNoBytesOfThem()
    {
        using var app = Open(live);
        Run(app, $"""
            PRAGMA journal_mode=WAL;
            CREATE TABLE kept(t);
            INSERT INTO kept VALUES('{Kept}');
            CREATE TABLE "odd ""name]; --"(t);
            INSERT INTO "odd ""name]; --" VALUES('{Marker}-odd');
            CREATE TABLE Sessions(id INTEGER PRIMARY KEY, t TEXT UNIQUE);
            INSERT INTO Sessions(t) VALUES('{Marker}-row');
            CREATE VIRTUAL TABLE search USING fts5(t);
            INSERT INTO search VALUES('{Marker}own');
            CREATE VIRTUAL TABLE older USING fts4(t);
            INSERT INTO older VALUES('{Marker}four');
            CREATE VIRTUAL TABLE outside USING fts5(t, content='Sessions', content_rowid='id');
            INSERT INTO outside(rowid, t) VALUES(1, '{Marker}outside');
            CREATE VIRTUAL TABLE listed USING fts5(t, content="kept");
            INSERT INTO listed(rowid, t) VALUES(1, '{Marker}listed');
            CREATE VIRTUAL TABLE bare USING fts5(t, content='');
            INSERT INTO bare(rowid, t) VALUES(1, '{Marker}bare');
            ANALYZE;
            -- The planner's samples, as a SQLite built with STAT4 writes them. The one here is not.
            PRAGMA writable_schema=ON;
            CREATE TABLE sqlite_stat4(tbl, idx, neq, nlt, ndlt, sample);
            INSERT INTO sqlite_stat4 VALUES('Sessions', 'sqlite_autoindex_Sessions_1', '1', '0', '0', CAST('{Marker}-sample' AS BLOB));
            """);
        var liveBytes = await LiveBytesAsync();
        foreach (var stored in new[] { "-odd", "-row", "-sample", "own", "four", "outside", "listed", "bare" })
        {
            // A full-text index shares the start of a word with the word before it, so only the end is sure to be there.
            Contains(liveBytes, "secretmarker" + stored).ShouldBeTrue(stored);
        }

        var copy = await CopyAsync("odd \"name]; --", "sessions", "search", "older", "listed", "bare");

        var bytes = await File.ReadAllBytesAsync(copy);
        Contains(bytes, "secretmarker").ShouldBeFalse();
        Contains(bytes, Kept).ShouldBeTrue();
        Rows(copy, "SELECT t FROM kept").ShouldBe([Kept]);
        Rows(copy, "SELECT count(*) FROM Sessions").ShouldBe(["0"]);
        Rows(live, "SELECT t FROM Sessions").ShouldBe([Marker + "-row"]);
    }

    [Test]
    public async Task Copy_WhenExcludedTableHasDependants_ShouldLeaveTheirRows()
    {
        using var app = Open(live);
        Run(app, """
            PRAGMA foreign_keys=ON;
            CREATE TABLE parents(id INTEGER PRIMARY KEY);
            CREATE TABLE children(parent REFERENCES parents(id) ON DELETE CASCADE);
            CREATE TABLE audit(t);
            CREATE TRIGGER gone AFTER DELETE ON parents BEGIN INSERT INTO audit VALUES('deleted'); END;
            INSERT INTO parents VALUES(1);
            INSERT INTO children VALUES(1);
            """);

        var copy = await CopyAsync("parents");

        Rows(copy, "SELECT count(*) FROM parents").ShouldBe(["0"]);
        Rows(copy, "SELECT parent FROM children").ShouldBe(["1"]);
        Rows(copy, "SELECT count(*) FROM audit").ShouldBe(["0"]);
        Rows(copy, "SELECT name FROM sqlite_schema WHERE type = 'trigger'").ShouldBe(["gone"]);
    }

    [Test]
    public async Task Copy_WhenFullTextTableExists_ShouldStillSearch()
    {
        using var app = Open(live);
        Run(app, """
            CREATE VIRTUAL TABLE search USING fts5(t);
            INSERT INTO search VALUES('a quick fox');
            CREATE TABLE pages(id INTEGER PRIMARY KEY, t);
            INSERT INTO pages VALUES(7, 'a slow hound');
            CREATE VIRTUAL TABLE outside USING fts5(t, content=pages, content_rowid=id);
            INSERT INTO outside(rowid, t) VALUES(7, 'a slow hound');
            CREATE TABLE other(t);
            """);

        var copy = await CopyAsync("other");

        Rows(copy, "SELECT t FROM search WHERE search MATCH 'fox'").ShouldBe(["a quick fox"]);
        Rows(copy, "SELECT rowid FROM outside WHERE outside MATCH 'hound'").ShouldBe(["7"]);
    }

    [Test]
    public async Task Copy_WhenRunning_ShouldKeepTheTemporaryFileOwnerOnly()
    {
        using var app = Open(live);
        Run(app, "CREATE TABLE notes(t); INSERT INTO notes VALUES('a'); BEGIN EXCLUSIVE");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var watcher = new FileSystemWatcher(temp);
        var created = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Created += (_, file) => created.TrySetResult(file.FullPath);
        watcher.EnableRaisingEvents = true;
        var seen = new List<(string Name, UnixFileMode Mode)>();
        using var output = new ProbeStream(() => seen.AddRange(TempFiles()));

        var copying = Database().CopyAsync(output, timeout.Token);
        await using var registration = timeout.Token.Register(() => created.TrySetCanceled());
        var path = await created.Task;
        var whileCopying = Mode(path);
        Run(app, "COMMIT");
        await copying;

        whileCopying.ShouldBe(OwnerOnly);
        seen.ShouldBe([(Path.GetFileName(path), OwnerOnly)]);
        TempFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenCancelledOrFailing_ShouldLeaveNoFileAfterAFailedOutput()
    {
        Notes();
        var seen = 0;
        using var output = new ProbeStream(() =>
        {
            var path = Directory.GetFiles(temp).Single();
            foreach (var sidecar in new[] { "-journal", "-wal", "-shm" })
            {
                File.WriteAllText(path + sidecar, Marker);
            }

            seen = TempFiles().Count;
            throw new IOException("the disk went away");
        });

        var failure = await Should.ThrowAsync<DatabaseCopyException>(() => Database().CopyAsync(output, CancellationToken.None));

        failure.Message.ShouldContain("the disk went away");
        seen.ShouldBe(4);
        TempFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenCancelledOrFailing_ShouldLeaveNoFileAfterACancelledOutput()
    {
        Notes();
        using var cancellation = new CancellationTokenSource();
        var seen = 0;
        using var output = new ProbeStream(() =>
        {
            seen = TempFiles().Count;
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        });

        await Should.ThrowAsync<OperationCanceledException>(() => Database().CopyAsync(output, cancellation.Token));

        seen.ShouldBe(1);
        TempFiles().ShouldBeEmpty();
    }

    [TestCase("delete")]
    [TestCase("wal")]
    public async Task Copy_WhenCancelledOrFailing_ShouldLeaveNoFileAfterCancellingWhileSqliteWorks(string journalMode)
    {
        using var app = Open(live);
        Run(app, $"PRAGMA journal_mode={journalMode}; PRAGMA locking_mode=EXCLUSIVE; CREATE TABLE notes(t); BEGIN EXCLUSIVE");
        using var cancellation = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var watcher = new FileSystemWatcher(temp);
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Created += (_, _) => created.TrySetResult();
        watcher.EnableRaisingEvents = true;
        await using var registration = timeout.Token.Register(() => created.TrySetCanceled());
        using var output = new MemoryStream();

        var copying = Database().CopyAsync(output, cancellation.Token);
        await created.Task;
        await cancellation.CancelAsync();
        await app.DisposeAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => copying);
        output.Length.ShouldBe(0);
        TempFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenCancelledOrFailing_ShouldLeaveNoFileWhenCancelledBeforeItStarts()
    {
        Notes();
        using var output = new MemoryStream();

        await Should.ThrowAsync<OperationCanceledException>(() => Database().CopyAsync(output, new CancellationToken(true)));

        output.Length.ShouldBe(0);
        TempFiles().ShouldBeEmpty();
    }

    [TestCase("missing")]
    [TestCase("not a database")]
    [TestCase("broken rule")]
    public async Task Copy_WhenCancelledOrFailing_ShouldLeaveNoFileWhenSqliteFails(string fault)
    {
        if (fault == "not a database")
        {
            await File.WriteAllTextAsync(live, new string('x', 4096));
        }
        else if (fault == "broken rule")
        {
            using var app = Open(live);
            Run(app, "CREATE TABLE notes(n CHECK (n > 0)); PRAGMA ignore_check_constraints=ON; INSERT INTO notes VALUES(-1)");
        }

        using var output = new MemoryStream();

        var failure = await Should.ThrowAsync<DatabaseCopyException>(() => Database().CopyAsync(output, CancellationToken.None));

        failure.Message.ShouldContain(fault == "broken rule" ? "CHECK constraint" : "could not be copied");
        output.Length.ShouldBe(0);
        TempFiles().ShouldBeEmpty();
        File.Exists(live).ShouldBe(fault != "missing");
    }

    [Test]
    public async Task Copy_WhenExcludedTableMissing_ShouldFailNamingIt()
    {
        Notes();
        using var app = Open(live);
        Run(app, "CREATE VIEW shown AS SELECT t FROM notes");
        using var output = new MemoryStream();

        foreach (var name in new[] { "nowhere", "shown" })
        {
            var failure = await Should.ThrowAsync<DatabaseCopyException>(() => Database("notes", name).CopyAsync(output, CancellationToken.None));
            failure.Message.ShouldContain($"'{name}'");
        }

        output.Length.ShouldBe(0);
        TempFiles().ShouldBeEmpty();
    }

    [TestCase("")]
    [TestCase("Password=hunter2;hunter3=x")]
    public async Task Copy_WhenTheConnectionStringIsUnusable_ShouldFailWithoutQuotingIt(string connectionString)
    {
        using var output = new MemoryStream();
        var database = new SqliteBackupDatabase(connectionString, new SqliteCopyOptions(), Files(), TimeProvider.System);

        var failure = await Should.ThrowAsync<DatabaseCopyException>(() => database.CopyAsync(output, CancellationToken.None));

        failure.ToString().ShouldNotContain("hunter", Case.Insensitive);
        output.Length.ShouldBe(0);
    }

    [Test]
    public async Task Copy_WhenRowidsHaveGaps_ShouldKeepThem()
    {
        using var app = Open(live);
        Run(app, """
            CREATE TABLE bare(t);
            INSERT INTO bare(rowid, t) VALUES(2, 'beta'), (3, 'gamma'), (900, 'delta');
            CREATE TABLE indexed(t UNIQUE);
            INSERT INTO indexed(rowid, t) VALUES(2, 'beta'), (900, 'delta');
            CREATE VIRTUAL TABLE search USING fts5(t, content='bare');
            INSERT INTO search(search) VALUES('rebuild');
            """);

        var copy = await CopyAsync();

        Rows(copy, "SELECT rowid FROM bare ORDER BY rowid").ShouldBe(["2", "3", "900"]);
        Rows(copy, "SELECT rowid FROM indexed ORDER BY rowid").ShouldBe(["2", "900"]);
        Rows(copy, "SELECT t FROM search WHERE search MATCH 'beta'").ShouldBe(["beta"]);
    }

    [Test]
    public async Task Copy_WhenAnUnrelatedTableIsExcluded_ShouldKeepRowidsAndSearch()
    {
        using var app = Open(live);
        Run(app, """
            CREATE TABLE notes(t);
            INSERT INTO notes(rowid, t) VALUES(2, 'beta'), (3, 'gamma');
            CREATE VIRTUAL TABLE search USING fts5(t, content='notes');
            INSERT INTO search(search) VALUES('rebuild');
            CREATE TABLE sessions(t);
            INSERT INTO sessions VALUES('s');
            """);

        var copy = await CopyAsync("sessions");

        Rows(copy, "SELECT rowid FROM notes ORDER BY rowid").ShouldBe(["2", "3"]);
        Rows(copy, "SELECT t FROM search WHERE search MATCH 'beta'").ShouldBe(["beta"]);
    }

    [Test]
    public async Task Copy_WhenRowsExcluded_ShouldKeepBothTemporaryFilesOwnerOnlyAndLeaveNeither()
    {
        using var app = Open(live);
        Run(app, "CREATE TABLE notes(t); INSERT INTO notes VALUES('a'); CREATE TABLE sessions(t)");
        var seen = new List<(string Name, UnixFileMode Mode)>();
        using var output = new ProbeStream(() =>
        {
            seen.AddRange(TempFiles());
            foreach (var path in Directory.GetFiles(temp))
            {
                File.WriteAllText(path + "-journal", Marker);
            }

            throw new IOException("the disk went away");
        });

        await Should.ThrowAsync<DatabaseCopyException>(() => Database("sessions").CopyAsync(output, CancellationToken.None));

        seen.Select(file => file.Mode).ShouldBe([OwnerOnly, OwnerOnly]);
        TempFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenRowsExcluded_ShouldPutNothingInSqlitesTemporaryFolder()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "sqlite-temp")).FullName;
        using var app = Open(live);
        Run(app, """
            CREATE TABLE kept(t);
            CREATE TABLE gone(id INTEGER PRIMARY KEY, t);
            CREATE VIRTUAL TABLE own USING fts5(t);
            CREATE VIRTUAL TABLE outside USING fts5(t, content='gone', content_rowid='id');
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 8000)
              INSERT INTO kept SELECT hex(randomblob(500)) FROM n;
            INSERT INTO gone(t) SELECT t FROM kept;
            INSERT INTO own SELECT t FROM kept;
            INSERT INTO outside(outside) VALUES('rebuild');
            """);
        var twin = Path.Combine(root, "twin.db");
        Run(app, $"VACUUM INTO '{twin}'");
        var names = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var sentinels = System.Threading.Channels.Channel.CreateUnbounded<string>();
        using var watcher = new FileSystemWatcher(folder);
        watcher.Created += (_, file) =>
        {
            names.Enqueue(file.Name!);
            if (file.Name!.StartsWith("sentinel", StringComparison.Ordinal))
            {
                sentinels.Writer.TryWrite(file.Name);
            }
        };
        watcher.EnableRaisingEvents = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // SQLite's setting for the whole process.
        Run(app, $"PRAGMA temp_store_directory='{folder}'");
        try
        {
            // What is seen here must be able to see a temporary file: a plain VACUUM writes one.
            using (var other = Open(twin))
            {
                Run(other, "VACUUM");
            }

            await File.WriteAllTextAsync(Path.Combine(folder, "sentinel-before"), "", timeout.Token);
            await sentinels.Reader.ReadAsync(timeout.Token);
            names.ShouldContain(name => name.StartsWith("etilqs_", StringComparison.Ordinal));
            names.Clear();

            await CopyAsync("gone", "own");

            await File.WriteAllTextAsync(Path.Combine(folder, "sentinel-after"), "", timeout.Token);
            await sentinels.Reader.ReadAsync(timeout.Token);
            names.ShouldBe(["sentinel-after"]);
        }
        finally
        {
            Run(app, "PRAGMA temp_store_directory=''");
        }
    }

    [Test]
    public void Open_WhenConnected_ShouldKeepTemporaryDataInMemory()
    {
        using var session = SqliteSession.Open($"Data Source={live};Pooling=False", TimeProvider.System, CancellationToken.None);

        session.Text("PRAGMA temp_store").ShouldBe("2");
    }

    [Test]
    public void Read_WhenAPlainVacuumRenumbers_ShouldGiveNumbersThatRequireRefuses()
    {
        using var app = Open(live);
        Run(app, """
            CREATE TABLE bare(t);
            CREATE TABLE named("RowId" TEXT PRIMARY KEY);
            CREATE TABLE "odd ""%name"(t);
            CREATE TABLE numbered(id INTEGER PRIMARY KEY);
            CREATE TABLE keyed(k TEXT PRIMARY KEY) WITHOUT ROWID;
            CREATE VIRTUAL TABLE search USING fts5(t);
            INSERT INTO bare(rowid, t) VALUES(2, 'a'), (9223372036854775807, 'b'), (9223372036854775806, 'c');
            """);
        using var session = SqliteSession.Open($"Data Source={live};Pooling=False", TimeProvider.System, CancellationToken.None);
        var before = SqliteRowids.Read(session);

        session.Run("VACUUM");
        var failure = Should.Throw<DatabaseCopyException>(() => SqliteRowids.Require(before, SqliteRowids.Read(session)));

        failure.Message.ShouldContain("'bare'");
        before.Keys.Where(table => !table.StartsWith("search_", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
            .ShouldBe(["bare", "named", "odd \"%name"]);
    }

    [TestCase(3027002, "3.27.2")]
    [TestCase(3008011, "3.8.11")]
    public void Require_WhenSqliteIsOlderThanNeeded_ShouldNameBothVersions(int number, string version)
    {
        var failure = Should.Throw<DatabaseCopyException>(() => SqliteLibrary.Require(number));

        failure.Message.ShouldContain("3.28.0 or later");
        failure.Message.ShouldContain(version);
    }

    [Test]
    public void Require_WhenSqliteIsNewEnough_ShouldAccept()
    {
        Should.NotThrow(() => SqliteLibrary.Require(3028000));
    }

    [TestCase("Data Source={0};Cache=Shared")]
    [TestCase("Data Source=file:{0}?cache=shared")]
    public async Task Copy_WhenTheAppSharesItsCache_ShouldNotJoinIt(string format)
    {
        var connectionString = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, live);
        using var writer = new SqliteConnection(connectionString + ";Pooling=False");
        await writer.OpenAsync();
        Run(writer, "PRAGMA journal_mode=WAL; CREATE TABLE notes(t); INSERT INTO notes VALUES('committed'); BEGIN; INSERT INTO notes VALUES('open')");
        var path = Path.Combine(root, "copy.db");

        await using (var output = File.Create(path))
        {
            await Connected(connectionString).CopyAsync(output, CancellationToken.None);
        }

        Rows(path, "SELECT t FROM notes").ShouldBe(["committed"]);
        Run(writer, "ROLLBACK");
    }

    [TestCase("rw")]
    [TestCase("rwc")]
    [TestCase("ro")]
    public async Task Copy_WhenTheDataSourceSetsAnAccessMode_ShouldCopyAllTheSame(string mode)
    {
        Notes();
        using var output = new MemoryStream();

        await Connected($"Data Source=file:{live}?mode={mode}").CopyAsync(output, CancellationToken.None);

        output.Length.ShouldBeGreaterThan(0);
        TempFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenAPasswordCantBeUsed_ShouldFailWithoutQuotingIt()
    {
        Notes();
        using var output = new MemoryStream();

        var failure = await Should.ThrowAsync<DatabaseCopyException>(
            () => Connected($"Data Source={live};Password=hunter2").CopyAsync(output, CancellationToken.None));

        failure.ToString().ShouldNotContain("hunter2");
        output.Length.ShouldBe(0);
        TempFiles().ShouldBeEmpty();
    }

    [TestCase("Data Source=:memory:")]
    [TestCase("Data Source=live.db;Mode=Memory")]
    [TestCase("Data Source=file::memory:")]
    [TestCase("Data Source=file:")]
    [TestCase("Data Source=file:shared?mode=memory&cache=shared")]
    public async Task Copy_WhenTheDatabaseIsInMemory_ShouldFail(string connectionString)
    {
        using var output = new MemoryStream();

        var failure = await Should.ThrowAsync<DatabaseCopyException>(() => Connected(connectionString).CopyAsync(output, CancellationToken.None));

        failure.Message.ShouldContain("in memory");
        output.Length.ShouldBe(0);
    }

    [Test]
    public async Task Copy_WhenCancelledWhileTheSourceIsLocked_ShouldReturnSoon()
    {
        Notes();
        using var app = Open(live);
        Run(app, "BEGIN EXCLUSIVE");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        using var output = new MemoryStream();
        var started = TimeProvider.System.GetTimestamp();

        await Should.ThrowAsync<OperationCanceledException>(
            () => Connected($"Data Source={live};Default Timeout=0").CopyAsync(output, cancellation.Token));

        TimeProvider.System.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromSeconds(5));
        TempFiles().ShouldBeEmpty();
    }

    [Test]
    public async Task Copy_WhenTheSourceStaysLocked_ShouldGiveUp()
    {
        Notes();
        using var app = Open(live);
        Run(app, "BEGIN EXCLUSIVE");
        using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var failure = await Should.ThrowAsync<DatabaseCopyException>(
            () => Connected($"Data Source={live};Default Timeout=0", new HurriedClock()).CopyAsync(output, timeout.Token));

        failure.Message.ShouldContain("locked");
        TempFiles().ShouldBeEmpty();
    }

    [Test]
    public void From_WhenTheDiskIsFull_ShouldNameTheTemporaryFolder()
    {
        var failure = SqliteCopyFailure.From(new SqliteException("database or disk is full", 13), "/backup-temp");

        failure.Message.ShouldBe("The disk is full. The database is copied in the temporary folder '/backup-temp'.");
    }

    // Windows has no such modes, so there is nothing to see there.
    private static UnixFileMode Mode(string path) => OperatingSystem.IsWindows() ? OwnerOnly : File.GetUnixFileMode(path);

    private static bool Contains(byte[] bytes, string value) => bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(value)) >= 0;

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        return connection;
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> Rows(string path, string sql)
    {
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        }

        return rows;
    }

    private void Notes()
    {
        using var app = Open(live);
        Run(app, "CREATE TABLE notes(t); INSERT INTO notes VALUES('a')");
    }

    private async Task<byte[]> LiveBytesAsync()
    {
        byte[] log = File.Exists(live + "-wal") ? await File.ReadAllBytesAsync(live + "-wal") : [];
        return [.. await File.ReadAllBytesAsync(live), .. log];
    }

    private BackupTempFiles Files()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["APP_BACKUP_TEMP"] = temp })
            .Build();
        return new BackupTempFiles(new BackupsOptions("app", "App", "APP_BACKUP_"), configuration, TimeProvider.System);
    }

    private SqliteBackupDatabase Database(params string[] excluded) =>
        new($"Data Source={live}", new SqliteCopyOptions { ExcludeRowsOf = excluded }, Files(), TimeProvider.System);

    private SqliteBackupDatabase Connected(string connectionString, TimeProvider? clock = null) =>
        new(connectionString, new SqliteCopyOptions(), Files(), clock ?? TimeProvider.System);

    private async Task<string> CopyAsync(params string[] excluded)
    {
        var path = Path.Combine(root, "copy.db");
        await using var output = File.Create(path);
        await Database(excluded).CopyAsync(output, CancellationToken.None);
        return path;
    }

    private IReadOnlyList<(string Name, UnixFileMode Mode)> TempFiles() =>
        Directory.GetFiles(temp)
            .Select(path => (Path.GetFileName(path), Mode(path)))
            .ToList();

    // Ten seconds pass between one look at the time and the next.
    private sealed class HurriedClock : TimeProvider
    {
        private long seconds;

        public override long TimestampFrequency => 1;

        public override long GetTimestamp() => Interlocked.Add(ref seconds, 10);
    }

    // Looks at the world when the copy starts to be written out.
    private sealed class ProbeStream(Action onWrite) : MemoryStream
    {
        private bool looked;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!looked)
            {
                looked = true;
                onWrite();
            }

            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
