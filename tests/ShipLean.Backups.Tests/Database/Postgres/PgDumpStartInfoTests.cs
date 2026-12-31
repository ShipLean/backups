using System.Diagnostics;
using ShipLean.Backups.Database.Postgres;

namespace ShipLean.Backups.Tests.Database.Postgres;

// What the pg_dump process is started with.
[TestFixture]
public class PgDumpStartInfoTests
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

    [Test]
    public void Start_WhenBuilt_ShouldKeepPasswordOutOfArguments()
    {
        var start = Create(ConnectionOnly);

        start.ArgumentList.ShouldBe(["--format=custom", "--no-owner", "--no-privileges", "--no-password"]);
        start.Arguments.ShouldNotContain(Secret);
        start.Environment["PGPASSWORD"].ShouldBe(Secret);
        start.Environment["PGHOST"].ShouldBe("db.example");
        start.Environment["PGPORT"].ShouldBe("5433");
        start.Environment["PGDATABASE"].ShouldBe("app");
        start.Environment["PGUSER"].ShouldBe("app");
        start.Environment["PGAPPNAME"].ShouldBe("my-app-backup");
    }

    [Test]
    public void Start_WhenMultipleHosts_ShouldRefuse()
    {
        var thrown = Should.Throw<DatabaseCopyException>(() => Create("Host=a.example,b.example;Database=app;Username=app"));

        thrown.Message.ShouldContain("is not supported for backups");
    }

    [Test]
    public void Start_WhenKerberosServiceSet_ShouldRefuse()
    {
        var thrown = Should.Throw<DatabaseCopyException>(
            () => Create("Host=a.example;Database=app;Username=app;Password=" + Secret + ";Kerberos Service Name=other"));

        thrown.Message.ShouldContain("is not supported for backups");
        thrown.Message.ShouldNotContain(Secret);
    }

    [Test]
    public void Start_WhenParentHasPgService_ShouldNotPassIt()
    {
        var parent = new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin",
            ["LANG"] = "C.UTF-8",
            ["TZ"] = "UTC",
            ["PGSERVICE"] = "prod",
            ["PGOPTIONS"] = "-c statement_timeout=1",
            ["PGPASSFILE"] = "/home/someone/.pgpass",
            ["PGHOST"] = "other.example",
            ["PGSSLMODE"] = "disable",
            ["AWS_SECRET_ACCESS_KEY"] = "must-not-leak",
        };

        var start = Create(ConnectionOnly, parent: parent);

        start.Environment.ContainsKey("PGSERVICE").ShouldBeFalse();
        start.Environment.ContainsKey("PGOPTIONS").ShouldBeFalse();
        start.Environment.ContainsKey("AWS_SECRET_ACCESS_KEY").ShouldBeFalse();
        start.Environment["PGPASSFILE"].ShouldBe("/dev/null");
        start.Environment["PGSERVICEFILE"].ShouldBe("/dev/null");
        start.Environment["PGHOST"].ShouldBe("db.example");
        start.Environment["PGSSLMODE"].ShouldBe("prefer");
        start.Environment["PATH"].ShouldBe("/usr/bin");
        start.Environment["LANG"].ShouldBe("C.UTF-8");
        start.Environment["TZ"].ShouldBe("UTC");
        start.Environment.Keys.Order(StringComparer.Ordinal).ShouldBe(
        [
            "HOME", "LANG", "PATH", "PGAPPNAME", "PGDATABASE", "PGGSSENCMODE", "PGHOST", "PGPASSFILE", "PGPASSWORD", "PGPORT",
            "PGSERVICEFILE", "PGSSLMODE", "PGSYSCONFDIR", "PGUSER", "TZ",
        ]);
    }

    [Test]
    public void Start_WhenSslModeVerifyFull_ShouldMapRootCert()
    {
        var start = Create(ConnectionOnly + ";SSL Mode=VerifyFull;Root Certificate=/certs/ca.pem;SSL Certificate=/certs/c.pem;SSL Key=/certs/k.pem");

        start.Environment["PGSSLMODE"].ShouldBe("verify-full");
        start.Environment["PGSSLROOTCERT"].ShouldBe("/certs/ca.pem");
        start.Environment["PGSSLCERT"].ShouldBe("/certs/c.pem");
        start.Environment["PGSSLKEY"].ShouldBe("/certs/k.pem");
    }

    [Test]
    public void Start_WhenGssEncryptionRequired_ShouldMapIt()
    {
        Create(ConnectionOnly + ";Gss Encryption Mode=Require").Environment["PGGSSENCMODE"].ShouldBe("require");
    }

    [Test]
    public void Start_WhenHomeHasPgpass_ShouldNotReadIt()
    {
        var parentHome = NewFolder();
        File.WriteAllText(Path.Combine(parentHome, ".pgpass"), $"db.example:5433:app:app:{Secret}\n");
        var parent = new Dictionary<string, string?> { ["HOME"] = parentHome, ["PATH"] = "/usr/bin" };
        var ownHome = NewFolder();

        var start = Create("Host=db.example;Database=app;Username=app", ownHome, parent);

        start.Environment["HOME"].ShouldBe(ownHome);
        start.Environment["PGSYSCONFDIR"].ShouldBe(ownHome);
        start.Environment["PGPASSFILE"].ShouldBe("/dev/null");
        start.Environment.ContainsKey("PGPASSWORD").ShouldBeFalse();
        Directory.GetFileSystemEntries(ownHome).ShouldBeEmpty();
    }

    private ProcessStartInfo Create(string connectionString, string? home = null, IReadOnlyDictionary<string, string?>? parent = null)
        => PgDumpStartInfo.Create(connectionString, "pg_dump", home ?? NewFolder(), parent ?? new Dictionary<string, string?>(), "my-app-backup");

    private string NewFolder()
    {
        var folder = Directory.CreateTempSubdirectory("backups-dumptest-").FullName;
        _folders.Add(folder);
        return folder;
    }
}
