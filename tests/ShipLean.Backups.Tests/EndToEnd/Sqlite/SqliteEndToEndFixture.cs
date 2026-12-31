using System.Security.Cryptography;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// Each test has a folder of its own: the app's disk, the backup destination and what a restore writes.
public abstract class SqliteEndToEndFixture
{
    protected string Root { get; private set; } = "";
    protected string Destination => Path.Combine(Root, "destination");

    [OneTimeSetUp]
    public void LoadSqlite() => SQLitePCL.Batteries_V2.Init();

    [SetUp]
    public void CreateRoot()
    {
        Root = Directory.CreateTempSubdirectory("backups-e2e-").FullName;
        Directory.CreateDirectory(Destination);
    }

    [TearDown]
    public void DeleteRoot() => Directory.Delete(Root, recursive: true);

    protected string Folder(string name)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    // A nested key, a space and a letter outside ASCII, an empty file and one of several encryption chunks.
    protected static async Task AddFilesAsync(NotesApp app)
    {
        await app.Files.SaveAsync("photo.png", "image/png", RandomNumberGenerator.GetBytes(2000));
        await app.Files.SaveAsync("2026/03/voice note é.m4a", "audio/mp4", RandomNumberGenerator.GetBytes(70_000));
        await app.Files.SaveAsync("empty.txt", "text/plain; charset=utf-8", []);
        await app.Files.SaveAsync("scan.pdf", "application/pdf", RandomNumberGenerator.GetBytes(3 * 1024 * 1024));
    }

    // The version of each file, as the app's source names it.
    protected static async Task<IReadOnlyDictionary<string, string>> VersionsAsync(NotesApp app) =>
        await app.Files.ListAsync(default).ToDictionaryAsync(file => file.Key, file => file.Version!);

    // Where a versioned file's copy lies at the destination.
    protected static string Copy(int generation, IReadOnlyDictionary<string, string> versions, string key) =>
        $"versioned/g{generation}/{versions[key]}/{key}.slbk";

    // Every object at the destination, as a path from its root.
    protected IReadOnlyList<string> DestinationObjects() =>
        Directory.EnumerateFiles(Destination, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(Destination, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)
            .ToList();

    // The whole destination downloaded with its folders kept.
    protected string Download(string name)
    {
        var download = Folder(name);
        foreach (var key in DestinationObjects())
        {
            var target = Path.Combine(download, key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(Destination, key), target);
        }

        return download;
    }
}
