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
