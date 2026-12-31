using System.Diagnostics;
using System.Text;

namespace ShipLean.Backups.Tests.Archive;

[TestFixture]
public class BackupArchiveTests
{
    private const string Key = "notes/café 中.txt";
    private static readonly string LongKey = $"attachments/{new string('a', 200)}";

    [Test]
    public async Task Archive_WhenWrittenToAWriteOnlyStream_ShouldReadBack()
    {
        var archive = await WriteAsync();
        using var input = new ForwardOnlyStream(new MemoryStream(archive));

        var entries = new List<(BackupArchiveEntryKind, string, string?, string)>();
        await foreach (var entry in new BackupArchiveReader(input).ReadAsync())
        {
            using var content = new MemoryStream();
            await entry.Content.CopyToAsync(content);
            entries.Add((entry.Kind, entry.Name, entry.ContentType, Encoding.UTF8.GetString(content.ToArray())));
        }

        entries.ShouldBe(
        [
            (BackupArchiveEntryKind.Database, "database.sqlite", null, "the database"),
            (BackupArchiveEntryKind.FolderFile, "keys/ring/key-1.tmp", null, "a key"),
            (BackupArchiveEntryKind.File, Key, "text/plain; charset=utf-8", "crème"),
            (BackupArchiveEntryKind.File, LongKey, "application/octet-stream", ""),
        ]);
        input.CanRead.ShouldBeTrue();
    }

    [Test]
    [Platform("Linux")]
    public async Task Archive_WhenUnpackedWithTar_ShouldGiveTheSameFiles()
    {
        var folder = Directory.CreateTempSubdirectory("backups-tar-tests-");
        try
        {
            var archive = Path.Combine(folder.FullName, "run.tar");
            await File.WriteAllBytesAsync(archive, await WriteAsync());
            var unpacked = folder.CreateSubdirectory("unpacked").FullName;

            using var tar = Process.Start(new ProcessStartInfo("tar", ["-xf", archive, "-C", unpacked]) { RedirectStandardError = true })!;
            var errors = await tar.StandardError.ReadToEndAsync();
            await tar.WaitForExitAsync();

            tar.ExitCode.ShouldBe(0, errors);
            var files = Directory.EnumerateFiles(unpacked, "*", SearchOption.AllDirectories)
                .ToDictionary(path => Path.GetRelativePath(unpacked, path), File.ReadAllText);
            files.ShouldBe(
                new Dictionary<string, string>
                {
                    ["database.sqlite"] = "the database",
                    ["folders/keys/ring/key-1.tmp"] = "a key",
                    [$"files/{Key}"] = "crème",
                    [$"files/{LongKey}"] = "",
                },
                ignoreOrder: true);
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(Path.Combine(unpacked, "database.sqlite"))
                    .ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Writer_WhenContentCannotSeek_ShouldThrow()
    {
        await using var writer = new BackupArchiveWriter(new MemoryStream());
        using var content = new ForwardOnlyStream(new MemoryStream([1]));

        await Should.ThrowAsync<ArgumentException>(() => writer.AddDatabaseAsync("dump", content));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFolderFileAsync("keys", "a", content));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFileAsync("a", "t", content));
    }

    [Test]
    public async Task Writer_WhenTheReaderWouldRefuseTheName_ShouldThrow()
    {
        using var output = new MemoryStream();
        await using var writer = new BackupArchiveWriter(output);
        using var content = new MemoryStream();

        await Should.ThrowAsync<ArgumentException>(() => writer.AddDatabaseAsync("a/b", content));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFolderFileAsync("..", "a", content));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFolderFileAsync("a/b", "c", content));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFolderFileAsync("keys", "../a", content));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFolderFileAsync("keys", "a\\b", content));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFileAsync("/a", "t", content));
        output.Length.ShouldBe(0);
    }

    // The header is written from the first length; the stream then gives more, or less, than that.
    [TestCase(1000, 5000, (byte)7)]
    [TestCase(1000, 9000, (byte)0)]
    [TestCase(0, 2000, (byte)7)]
    public async Task Writer_WhenAFileGrowsWhileItIsCopied_ShouldCutItAtTheHeaderLength(int stated, int actual, byte added)
    {
        var bytes = new byte[actual];
        bytes.AsSpan(0, stated).Fill(1);
        bytes.AsSpan(stated).Fill(added);
        using var output = new MemoryStream();
        await using (var writer = new BackupArchiveWriter(output))
        {
            await writer.AddFileAsync("grows", "t", new ChangingStream(bytes, stated));
            await writer.AddFileAsync("later", "t", Content("still there"));
        }

        output.Position = 0;
        var entries = new List<(string, string)>();
        await foreach (var entry in new BackupArchiveReader(output).ReadAsync())
        {
            using var content = new MemoryStream();
            await entry.Content.CopyToAsync(content);
            entries.Add((entry.Name, Encoding.UTF8.GetString(content.ToArray())));
        }

        entries.ShouldBe([("grows", new string('\u0001', stated)), ("later", "still there")]);
    }

    [Test]
    public async Task Writer_WhenAFileShrinksWhileItIsCopied_ShouldThrowNamingTheKey()
    {
        await using var writer = new BackupArchiveWriter(new MemoryStream());
        var content = new ChangingStream(Encoding.UTF8.GetBytes("top secret"), 3000);

        var error = await Should.ThrowAsync<IOException>(() => writer.AddFileAsync("notes/shrinks", "t", content));

        error.Message.ShouldContain("files/notes/shrinks");
        error.Message.ShouldNotContain("secret");
    }

    [Test]
    public async Task Writer_WhenAFileFailedBefore_ShouldRefuseTheNext()
    {
        await using var writer = new BackupArchiveWriter(new MemoryStream());
        await Should.ThrowAsync<IOException>(() => writer.AddFileAsync("shrinks", "t", new ChangingStream([1, 2, 3], 3000)));

        await Should.ThrowAsync<InvalidOperationException>(() => writer.AddFileAsync("later", "t", Content("lost otherwise")));
    }

    [TestCase("a\nb")]
    [TestCase("ab\n")]
    public async Task Writer_WhenANameHoldsALineFeed_ShouldThrow(string name)
    {
        using var output = new MemoryStream();
        await using var writer = new BackupArchiveWriter(output);

        await Should.ThrowAsync<ArgumentException>(() => writer.AddDatabaseAsync(name, Content("x")));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFolderFileAsync(name, "a", Content("x")));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFolderFileAsync("keys", name, Content("x")));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFileAsync(name, "t", Content("x")));
        output.Length.ShouldBe(0);
        BackupFileKey.IsValid(name).ShouldBeTrue();
    }

    // Half a surrogate pair is stored as another character. The cases are numbers: a test name can't hold one.
    [TestCase(0xD800)]
    [TestCase(0xDC00)]
    public async Task Writer_WhenTextHoldsHalfASurrogatePair_ShouldThrow(int half)
    {
        using var output = new MemoryStream();
        await using var writer = new BackupArchiveWriter(output);
        var text = $"a{(char)half}b";

        await Should.ThrowAsync<ArgumentException>(() => writer.AddFileAsync(text, "t", Content("x")));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFileAsync("a", text, Content("x")));
        output.Length.ShouldBe(0);
    }

    [Test]
    public async Task Writer_WhenNamesHoldOtherControlCharacters_ShouldReadBack()
    {
        // Every control character but NUL, which no key may hold, and the line feed.
        var controls = new string(Enumerable.Range(1, 0x9F).Select(code => (char)code)
            .Where(character => char.IsControl(character) && character != '\n').ToArray());
        var key = $"{controls}middle{controls}";
        using var output = new MemoryStream();
        await using (var writer = new BackupArchiveWriter(output))
        {
            await writer.AddFileAsync(key, controls, Content("x"));
        }

        output.Position = 0;
        var entries = new List<(string, string?)>();
        await foreach (var entry in new BackupArchiveReader(output).ReadAsync())
        {
            entries.Add((entry.Name, entry.ContentType));
        }

        entries.ShouldBe([(key, controls)]);
    }

    [TestCase("text/plain\nx")]
    [TestCase("")]
    public async Task Writer_WhenAContentTypeCannotBeStored_ShouldThrowNamingTheKey(string contentType)
    {
        // The empty case stands for one that is too long to store.
        var stored = contentType.Length > 0 ? contentType : new string('t', BackupArchiveWriter.MaxEntryTextBytes);
        await using var writer = new BackupArchiveWriter(new MemoryStream());

        var error = await Should.ThrowAsync<ArgumentException>(() => writer.AddFileAsync("notes/a", stored, Content("x")));

        error.Message.ShouldContain("files/notes/a");
    }

    [Test]
    public async Task Writer_WhenANameOrTheDatabaseComesTwice_ShouldThrow()
    {
        await using var writer = new BackupArchiveWriter(new MemoryStream());
        await writer.AddDatabaseAsync("dump", Content("x"));
        await writer.AddFileAsync("a", "t", Content("x"));

        await Should.ThrowAsync<ArgumentException>(() => writer.AddDatabaseAsync("sqlite", Content("x")));
        await Should.ThrowAsync<ArgumentException>(() => writer.AddFileAsync("a", "t", Content("x")));
    }

    private static async Task<byte[]> WriteAsync()
    {
        using var output = new MemoryStream();
        await using (var writer = new BackupArchiveWriter(new ForwardOnlyStream(output)))
        {
            await writer.AddDatabaseAsync("sqlite", Content("the database"));
            await writer.AddFolderFileAsync("keys", "ring/key-1.tmp", Content("a key"));
            await writer.AddFileAsync(Key, "text/plain; charset=utf-8", Content("crème"));
            await writer.AddFileAsync(LongKey, "application/octet-stream", Content(""));
        }

        output.CanWrite.ShouldBeTrue();
        return output.ToArray();
    }

    private static MemoryStream Content(string text) => new(Encoding.UTF8.GetBytes(text));
}
