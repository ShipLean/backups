using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ShipLean.Backups.Cli;
using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Cli;

// What ShipLean's own engine wrote, restored through the public commands with the real cipher. A recording with a single
// generation has that generation's fields at the top.
[TestFixture]
public class RecordedRestoreTests
{
    private static readonly BackupsOptions Options = new("shiplean", "ShipLean", "SHIPLEAN_BACKUP_") { FilesName = "attachments" };

    [TestCase("legacy-shiplean", 1)]
    [TestCase("legacy-shiplean", 2)]
    [TestCase("legacy-shiplean-edge", 1)]
    public async Task Restore_WhenTheBackupCameFromShipLean_ShouldGiveEveryFileAndTheDatabase(string recording, int generation)
    {
        var folder = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", recording);
        using var expected = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "expected.json")));
        var entry = expected.RootElement.TryGetProperty("generations", out var generations)
            ? generations.EnumerateArray().Single(g => g.GetProperty("generation").GetInt32() == generation)
            : expected.RootElement;
        var bucket = Path.Combine(folder, "bucket");
        var store = new InMemoryBackupFiles(new BackupFileRules(FileCopyMode.OneObjectPerFile));
        var options = new BackupCliOptions(Options, _ => store, "SHIPLEAN_BLOB_*", FileCopyMode.OneObjectPerFile);
        var passphrase = entry.GetProperty("passphrase").GetString()!;
        var configuration = new ConfigurationBuilder().Build();
        var database = entry.GetProperty("database").GetProperty("object").GetString()!;
        var scratch = Directory.CreateTempSubdirectory("backups-cli-recorded-").FullName;
        try
        {
            var error = new StringWriter();
            var dump = Path.Combine(scratch, "db.dump");

            // The passphrase comes from standard input here, as typed.
            var restored = await BackupCli.RunAsync(
                ["restore-blobs", "--in", Path.Combine(bucket, "backups", "e2e", "attachments", $"g{generation}")],
                new StringReader(passphrase + "\n"), TextWriter.Null, error, configuration, options);
            var decrypted = await BackupCli.RunAsync(
                ["decrypt-backup", "--in", Path.Combine(bucket, database), "--out", dump],
                new StringReader(passphrase + "\n"), TextWriter.Null, error, configuration, options);

            restored.ShouldBe(0, error.ToString());
            decrypted.ShouldBe(0, error.ToString());
            Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(dump)))
                .ShouldBe(entry.GetProperty("database").GetProperty("sha256").GetString());
            var files = entry.GetProperty("attachments").EnumerateArray().ToList();
            files.ShouldNotBeEmpty();
            (await store.ListAsync(CancellationToken.None).Select(f => f.Key).ToListAsync())
                .ShouldBe(files.Select(f => f.GetProperty("key").GetString()!), ignoreOrder: true);
            foreach (var file in files)
            {
                var stored = (await store.OpenAsync(file.GetProperty("key").GetString()!, CancellationToken.None)).ShouldNotBeNull();
                stored.ContentType.ShouldBe(file.GetProperty("contentType").GetString());
                Convert.ToHexStringLower(await SHA256.HashDataAsync(stored.Content)).ShouldBe(file.GetProperty("contentSha256").GetString());
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }
}
