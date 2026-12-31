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
    [TestCase("database.")]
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

    [TestCase("files/a", "files/a")]
    [TestCase("folders/keys/a", "folders/keys/a")]
    [TestCase("database.dump", "database.sqlite")]
    public async Task Reader_WhenANameOrTheDatabaseComesTwice_ShouldRefuse(string first, string second)
    {
        using var archive = await ArchiveAsync(File(first), File(second));

        await Should.ThrowAsync<InvalidDataException>(() => new BackupArchiveReader(archive).CheckAsync());
    }

    // Offset by offset, so that headers, attributes, data and padding are all cut. Only a cut that loses nothing but closing zeros passes.
    [TestCase(true)]
    [TestCase(false)]
    public async Task Check_WhenTheArchiveIsCutInsideAnEntry_ShouldThrow(bool seekable)
    {
        var (whole, ends) = await TwoEntriesAsync();
        var quiet = new List<int>();
        var others = new List<string>();

        for (var length = 0; length <= whole.Length; length++)
        {
            using var cut = new MemoryStream(whole[..length]);
            using Stream input = seekable ? cut : new ForwardOnlyStream(cut);
            try
            {
                await new BackupArchiveReader(input).CheckAsync();
                quiet.Add(length);
            }
            catch (Exception exception) when (exception is not InvalidDataException)
            {
                others.Add($"{length}: {exception.GetType().Name}");
            }
            catch (InvalidDataException)
            {
                // As it should be.
            }
        }

        others.ShouldBeEmpty();
        quiet.ShouldContain(whole.Length);
        quiet.ShouldAllBe(length => length >= ends[1]);
    }

    [Test]
    public async Task Reader_WhenTheContentOfACutEntryIsRead_ShouldThrow()
    {
        var (whole, ends) = await TwoEntriesAsync();
        using var cut = new MemoryStream(whole[..(ends[0] - 1000)]);

        await Should.ThrowAsync<InvalidDataException>(async () =>
        {
            await foreach (var entry in new BackupArchiveReader(cut).ReadAsync())
            {
                await entry.Content.CopyToAsync(Stream.Null);
                Assert.Fail("The cut entry was read to its end.");
            }
        });
    }

    // Type x is a PAX extended header, L a GNU long name. Both make TarReader allocate the size they claim.
    [TestCase('x', false)]
    [TestCase('g', false)]
    [TestCase('L', false)]
    [TestCase('x', true)]
    public async Task Reader_WhenAHeaderClaimsHugeMetadata_ShouldRefuseBeforeAllocating(char type, bool binary)
    {
        using var written = await ArchiveAsync(File("files/a"));
        var bytes = written.ToArray();
        bytes[156] = (byte)type;
        // 1.9 GB, as octal digits or as the binary form.
        byte[] size = binary ? [0x80, 0, 0, 0, 0, 0, 0, 0, 0x71, 0x3f, 0xb3, 0] : "16117754600\0"u8.ToArray();
        size.CopyTo(bytes, 124);
        Checksum(bytes);
        using var archive = new MemoryStream(bytes);
        var before = GC.GetTotalAllocatedBytes(precise: true);

        var error = await Should.ThrowAsync<InvalidDataException>(() => new BackupArchiveReader(archive).CheckAsync());

        error.Message.ShouldContain("claims");
        (GC.GetTotalAllocatedBytes(precise: true) - before).ShouldBeLessThan(200_000_000);
    }

    // Over 8 GiB the size is in a PAX attribute and not in the header. Made here with a small entry, whose content looks
    // like a header with huge metadata: a reader that missed the attribute would take it for one.
    [Test]
    public async Task Reader_WhenTheSizeIsInAnAttribute_ShouldFollowIt()
    {
        var content = new byte[512];
        content[156] = (byte)'x';
        "16117754600\0"u8.ToArray().CopyTo(content, 124);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, "database.dump", new Dictionary<string, string> { ["xize"] = "512" })
        {
            DataStream = new MemoryStream(content),
        };
        using var written = await ArchiveAsync(entry);
        var bytes = written.ToArray();
        bytes[bytes.AsSpan().IndexOf("xize=512"u8)] = (byte)'s';
        var header = bytes.AsSpan().IndexOf("database.dump\0"u8);
        "00000000000\0"u8.ToArray().CopyTo(bytes, header + 124);
        var block = bytes[header..(header + 512)];
        Checksum(block);
        block.CopyTo(bytes, header);
        using var archive = new MemoryStream(bytes);

        var read = new List<(string, long)>();
        await foreach (var found in new BackupArchiveReader(archive).ReadAsync())
        {
            using var copy = new MemoryStream();
            await found.Content.CopyToAsync(copy);
            read.Add((found.Name, copy.Length));
        }

        read.ShouldBe([("database.dump", 512L)]);
    }

    private static void Checksum(byte[] header)
    {
        header.AsSpan(148, 8).Fill((byte)' ');
        var sum = header.Take(512).Sum(value => value);
        System.Text.Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);
    }

    // A database and a file, and where each one ends.
    private static async Task<(byte[] Bytes, int[] Ends)> TwoEntriesAsync()
    {
        using var whole = new MemoryStream();
        var ends = new int[2];
        await using (var writer = new BackupArchiveWriter(whole))
        {
            await writer.AddDatabaseAsync("dump", new MemoryStream(new byte[3000]));
            ends[0] = (int)((whole.Length + 511) / 512 * 512);
            await writer.AddFileAsync("a", "t", new MemoryStream(new byte[700]));
            ends[1] = (int)((whole.Length + 511) / 512 * 512);
        }

        return (whole.ToArray(), ends);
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
