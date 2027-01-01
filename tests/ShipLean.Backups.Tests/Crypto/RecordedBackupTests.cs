using System.Security.Cryptography;
using System.Text.Json;
using ShipLean.Backups.Crypto;

namespace ShipLean.Backups.Tests.Crypto;

// Files that ShipLean's own engine wrote, recorded before it moved here. Each folder of Recordings holds the bucket's
// objects and an expected.json with each generation's passphrase and the SHA-256 of what each object decrypts to. One with
// a single generation has that generation's fields at the top.
[TestFixture]
public class RecordedBackupTests
{
    private static readonly string[] Recordings = ["legacy-shiplean", "legacy-shiplean-edge"];

    private readonly AesGcmBackupCipher _cipher = new(CipherTestOptions.ShipLean);

    [TestCaseSource(nameof(Files))]
    public async Task Decrypt_WhenFileCameFromShipLean_ShouldGiveTheRecordedBytes(string recording, int generation, string key, string sha256)
    {
        using var expected = Expected(recording);
        var passphrase = Generations(expected).Single(entry => entry.Number == generation).Entry.GetProperty("passphrase").GetString()!;
        await using var encrypted = File.OpenRead(Path.Combine(Folder(recording), "bucket", key));
        using var output = new MemoryStream();

        await _cipher.DecryptAsync(encrypted, output, passphrase, CancellationToken.None);

        Convert.ToHexStringLower(SHA256.HashData(output.ToArray())).ShouldBe(sha256);
    }

    // So that a recording can't drop out of the test above unnoticed: every object in its bucket has a case.
    [TestCaseSource(nameof(Recordings))]
    public void Recording_WhenListed_ShouldHaveACaseForEveryObject(string recording)
    {
        var bucket = Path.Combine(Folder(recording), "bucket");
        var objects = Directory.EnumerateFiles(bucket, "*.slbk", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(bucket, file).Replace(Path.DirectorySeparatorChar, '/'));

        var cases = Files().Where(file => (string)file.Arguments[0]! == recording).Select(file => (string)file.Arguments[2]!).ToList();

        cases.ShouldNotBeEmpty();
        cases.ShouldBe(objects, ignoreOrder: true);
    }

    private static IEnumerable<TestCaseData> Files()
    {
        foreach (var recording in Recordings)
        {
            using var expected = Expected(recording);
            foreach (var (number, generation) in Generations(expected))
            {
                var objects = generation.GetProperty("attachments").EnumerateArray().Prepend(generation.GetProperty("database"));
                foreach (var entry in objects)
                {
                    yield return new TestCaseData(recording, number, entry.GetProperty("object").GetString(), entry.GetProperty("sha256").GetString());
                }
            }
        }
    }

    private static IEnumerable<(int Number, JsonElement Entry)> Generations(JsonDocument expected) =>
        expected.RootElement.TryGetProperty("generations", out var generations)
            ? generations.EnumerateArray().Select(entry => (entry.GetProperty("generation").GetInt32(), entry))
            : [(1, expected.RootElement)];

    private static string Folder(string recording) => Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", recording);

    private static JsonDocument Expected(string recording) => JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder(recording), "expected.json")));
}
