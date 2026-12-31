namespace ShipLean.Backups.Tests.Names;

[TestFixture]
public class BackupObjectNamesTests
{
    private static readonly BackupObjectNames Names = new(new BackupsOptions("shiplean", "ShipLean", "SHIPLEAN_BACKUP_"));
    private static readonly DateTimeOffset StartedAt = new(2026, 10, 24, 16, 0, 5, TimeSpan.FromHours(2));
    private static readonly Guid RunId = Guid.Parse("0123abcd-4567-89ef-0123-456789abcdef");

    [Test]
    public void Run_WhenProductIsShipLean_ShouldMatchTodaysName()
    {
        var key = Names.Run("shiplean/", StartedAt, RunId, 3, "dump");

        key.ShouldBe("shiplean/database/shiplean-20261024T140005Z-89abcdef-g3.dump.slbk");
    }

    [Test]
    public void Run_WhenTwoRunsStartInSameSecond_ShouldDiffer()
    {
        var first = Names.Run("shiplean/", StartedAt, Guid.CreateVersion7(StartedAt), 1, "dump");
        var second = Names.Run("shiplean/", StartedAt, Guid.CreateVersion7(StartedAt), 1, "dump");

        first.ShouldNotBe(second);
    }

    [TestCase("dump")]
    [TestCase("sqlite")]
    [TestCase("tar")]
    public void ParseRun_WhenWrittenByRun_ShouldGiveTheGeneration(string extension)
    {
        var key = Names.Run("p/", StartedAt, RunId, 12, extension);

        var parsed = Names.TryParseRun("p/", key, out var generation);

        parsed.ShouldBeTrue();
        generation.ShouldBe(12);
        key.ShouldStartWith(BackupObjectNames.RunPrefix("p/"));
    }

    [TestCase("")]
    [TestCase("p/database/other-20261024T140005Z-89abcdef-g3.dump.slbk")]
    [TestCase("p/database/shiplean-extra-20261024T140005Z-89abcdef-g3.dump.slbk")]
    [TestCase("q/database/shiplean-20261024T140005Z-89abcdef-g3.dump.slbk")]
    [TestCase("p/database/old/shiplean-20261024T140005Z-89abcdef-g3.dump.slbk")]
    [TestCase("p/database/shiplean-20261024T140005Z-89abcdef-g3.dump")]
    [TestCase("p/database/shiplean-20261024T140005Z-89abcdef-g3.dump.slbk.bak")]
    [TestCase("p/database/shiplean-20261024T140005Z-89abcdef-g3.dump.slbk\n")]
    [TestCase("p/database/shiplean-20261024T140005Z-89abcdef-g.dump.slbk")]
    [TestCase("p/database/shiplean-20261024T140005Z-89abcdef-g99999999999.dump.slbk")]
    [TestCase("p/database/shiplean-20261024-89abcdef-g3.dump.slbk")]
    [TestCase("p/database/shiplean-20261024T140005Z-89abcdef-g03.dump.slbk")]
    [TestCase("p/database/shiplean-20261024T140005Z-89abcdef-g3\0.dump.slbk")]
    [TestCase("p/database/shiplean-99999999T999999Z-89abcdef-g3.dump.slbk")]
    [TestCase("p/database/shiplean-20260230T140005Z-89abcdef-g3.dump.slbk")]
    public void ParseRun_WhenNameIsForeign_ShouldRefuse(string key)
    {
        var parsed = Names.TryParseRun("p/", key, out var generation);

        parsed.ShouldBeFalse();
        generation.ShouldBe(0);
    }

    [TestCase("")]
    [TestCase("Dump")]
    [TestCase("tar.gz")]
    public void Run_WhenExtensionWouldNotParseBack_ShouldThrow(string extension)
    {
        Should.Throw<ArgumentException>(() => Names.Run("p/", StartedAt, RunId, 1, extension));
    }

    [Test]
    public void File_WhenUnversioned_ShouldMatchTodaysName()
    {
        var key = BackupObjectNames.File("shiplean/", 2, new BackupFile("attachments/9f1c2d3e"));

        key.ShouldBe("shiplean/attachments/g2/attachments/9f1c2d3e.slbk");
        key.ShouldStartWith(BackupObjectNames.FilePrefix("shiplean/", versioned: false));
    }

    [Test]
    public void File_WhenVersioned_ShouldUseAFolderOfItsOwn()
    {
        var key = BackupObjectNames.File("p/", 2, new BackupFile("a/b", "007"));

        key.ShouldBe("p/versioned/g2/007/a/b.slbk");
        key.ShouldStartWith(BackupObjectNames.FilePrefix("p/", versioned: true));
    }

    [TestCase("plain", null)]
    [TestCase("versioned/g1/007/a", null)]
    [TestCase("007/a", null)]
    [TestCase("a/b.slbk", null)]
    [TestCase("a", "007")]
    [TestCase("g2/008/a.slbk", "007")]
    [TestCase("attachments/g1/a", "007")]
    public void ParseFile_WhenKeyLooksLikeAVersionedName_ShouldRoundTrip(string fileKey, string? fileVersion)
    {
        var objectKey = BackupObjectNames.File("p/", 4, new BackupFile(fileKey, fileVersion));

        var parsed = BackupObjectNames.TryParseFile("p/", objectKey, out var generation, out var key, out var version);

        parsed.ShouldBeTrue();
        generation.ShouldBe(4);
        key.ShouldBe(fileKey);
        version.ShouldBe(fileVersion);
    }

    [TestCase("p/database/shiplean-20261024T140005Z-89abcdef-g3.dump.slbk")]
    [TestCase("q/attachments/g1/a.slbk")]
    [TestCase("p/attachments/g1/a")]
    [TestCase("p/attachments/g1.slbk")]
    [TestCase("p/attachments/gx/a.slbk")]
    [TestCase("p/attachments/g1/.slbk")]
    [TestCase("p/attachments/g1/../a.slbk")]
    [TestCase("p/attachments/g007/a.slbk")]
    [TestCase("p/attachments/g1\0/a.slbk")]
    [TestCase("p/versioned/g01/007/a.slbk")]
    [TestCase("p/versioned/g1/a.slbk")]
    [TestCase("p/versioned/g1/0-7/a.slbk")]
    public void ParseFile_WhenNameIsForeign_ShouldRefuse(string objectKey)
    {
        var parsed = BackupObjectNames.TryParseFile("p/", objectKey, out var generation, out var key, out var version);

        parsed.ShouldBeFalse();
        (generation, key, version).ShouldBe((0, "", null));
    }

    [TestCase("../a", null)]
    [TestCase("a.tmp", null)]
    [TestCase("a", "1/2")]
    public void File_WhenKeyOrVersionIsInvalid_ShouldThrow(string key, string? version)
    {
        Should.Throw<ArgumentException>(() => BackupObjectNames.File("p/", 1, new BackupFile(key, version)));
    }
}
