using System.Text.Json;
using Npgsql;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// What ShipLean's own engine wrote, restored with the package all the way into a database.
[TestFixture]
public class LegacyRestoreTests
{
    [TestCase(1)]
    [TestCase(2)]
    public async Task LegacyBackup_WhenRestoredWithThePackage_ShouldHoldTheRecordedRowsAndFiles(int generation)
    {
        var folder = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "legacy-shiplean");
        using var expected = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "expected.json")));
        var entry = expected.RootElement.GetProperty("generations").EnumerateArray().Single(g => g.GetProperty("generation").GetInt32() == generation);
        var passphrase = entry.GetProperty("passphrase").GetString()!;
        var scratch = Directory.CreateTempSubdirectory("backups-e2e-legacy-");
        try
        {
            var dump = Path.Combine(scratch.FullName, "database.dump");
            var store = Path.Combine(scratch.FullName, "files");
            var decrypted = await Restore.CliAsync(
                passphrase, store, "decrypt-backup", "--in", Path.Combine(folder, "bucket", entry.GetProperty("database").GetProperty("object").GetString()!), "--out", dump);
            decrypted.Exit.ShouldBe(0, decrypted.Error);
            var restored = await Restore.CliAsync(
                passphrase, store, "restore-blobs", "--in", Path.Combine(folder, "bucket", "backups", "e2e", "attachments", $"g{generation}"));
            restored.Exit.ShouldBe(0, restored.Error);

            await using var database = NpgsqlDataSource.Create(await Restore.DatabaseAsync(dump));

            foreach (var table in entry.GetProperty("rows").EnumerateObject())
            {
                // The names come from the recording.
                await using var count = database.CreateCommand(string.Concat("SELECT count(*) FROM ", table.Name));
                (await count.ExecuteScalarAsync()).ShouldBe((long)table.Value.GetInt32(), table.Name);
            }

            (await ColumnAsync(database, "SELECT name FROM attachment"))
                .ShouldBe(entry.GetProperty("attachmentNames").EnumerateArray().Select(n => n.GetString()!), ignoreOrder: true);
            var files = entry.GetProperty("attachments").EnumerateArray()
                .Select(f => string.Join(
                    " | ", f.GetProperty("key").GetString(), f.GetProperty("contentType").GetString(), f.GetProperty("contentSha256").GetString()))
                .ToList();
            files.ShouldNotBeEmpty();
            // Each restored file is one the restored database points at.
            entry.GetProperty("attachments").EnumerateArray().Select(f => f.GetProperty("key").GetString()!)
                .ShouldBeSubsetOf(await ColumnAsync(database, "SELECT storage_ref FROM attachment WHERE storage_ref IS NOT NULL"));
            new FolderStore(store).Contents()
                .Select(line => line.Split(" | "))
                .Select(parts => string.Join(" | ", parts[0], parts[1], parts[3]))
                .ShouldBe(files, ignoreOrder: true);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static async Task<IReadOnlyList<string>> ColumnAsync(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
