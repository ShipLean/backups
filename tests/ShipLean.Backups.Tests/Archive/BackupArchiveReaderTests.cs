using System.Formats.Tar;

namespace ShipLean.Backups.Tests.Archive;

[TestFixture]
public class BackupArchiveReaderTests
{
    [TestCase("files/../outside")]
    [TestCase("folders/keys/../../outside")]
    [TestCase("/database.dump")]
    [TestCase("files/a\\b")]
    [TestCase("other/a")]
    [TestCase("folders/loose")]
    [TestCase("notes.txt")]
    [TestCase("database.dump/a")]
    [TestCase("files/a.tmp")]
    public async Task Reader_WhenEntryEscapes_ShouldRefuse(string name)
    {
        using var archive = await ArchiveAsync(File(name));

        await Should.ThrowAsync<InvalidDataException>(() => new BackupArchiveReader(archive).CheckAsync());
    }

    [TestCase(TarEntryType.SymbolicLink)]
    [TestCase(TarEntryType.HardLink)]
    [TestCase(TarEntryType.Directory)]
    public async Task Reader_WhenEntryIsNotAFile_ShouldRefuse(TarEntryType type)
    {
        var entry = new PaxTarEntry(type, "folders/keys/a");
        if (type != TarEntryType.Directory)
        {
            entry.LinkName = "/etc/passwd";
        }

        using var archive = await ArchiveAsync(entry);

        await Should.ThrowAsync<InvalidDataException>(() => new BackupArchiveReader(archive).CheckAsync());
    }

    [Test]
    public async Task Reader_WhenAFileHasNoContentType_ShouldRefuse()
    {
        using var archive = await ArchiveAsync(new PaxTarEntry(TarEntryType.RegularFile, "files/a"));

        await Should.ThrowAsync<InvalidDataException>(() => new BackupArchiveReader(archive).CheckAsync());
    }

    [Test]
    public async Task Check_WhenALaterEntryIsBad_ShouldThrow()
    {
        using var archive = await ArchiveAsync(File("database.dump"), File("files/../outside"));
        var first = new List<string>();
        await Should.ThrowAsync<InvalidDataException>(async () =>
        {
            await foreach (var entry in new BackupArchiveReader(archive).ReadAsync())
            {
                first.Add(entry.Name);
            }
        });
        first.ShouldBe(["database.dump"]);
        archive.Position = 0;

        await Should.ThrowAsync<InvalidDataException>(() => new BackupArchiveReader(archive).CheckAsync());
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Check_WhenTheArchiveIsCutInsideAnEntry_ShouldThrow(bool seekable)
    {
        using var whole = new MemoryStream();
        await using (var writer = new BackupArchiveWriter(whole))
        {
            await writer.AddDatabaseAsync("dump", new MemoryStream(new byte[100_000]));
        }

        using var cut = new MemoryStream(whole.ToArray()[..50_000]);
        using Stream input = seekable ? cut : new ForwardOnlyStream(cut);

        var error = await Should.ThrowAsync<Exception>(() => new BackupArchiveReader(input).CheckAsync());

        error.ShouldBeAssignableTo<IOException>();
    }

    private static PaxTarEntry File(string name) =>
        new(TarEntryType.RegularFile, name, new Dictionary<string, string> { [BackupArchiveWriter.ContentTypeAttribute] = "t" })
        {
            DataStream = new MemoryStream([1, 2, 3]),
        };

    private static async Task<MemoryStream> ArchiveAsync(params PaxTarEntry[] entries)
    {
        var archive = new MemoryStream();
        await using (var tar = new TarWriter(archive, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                await tar.WriteEntryAsync(entry);
            }
        }

        archive.Position = 0;
        return archive;
    }
}
