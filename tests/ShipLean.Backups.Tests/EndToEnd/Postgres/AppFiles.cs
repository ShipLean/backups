using System.Runtime.CompilerServices;
using Npgsql;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// The app's files: a row in attachment and the bytes in its folder.
public sealed class AppFiles(NpgsqlDataSource database, AppFolder folder, FileGate gate) : IBackupFileSource
{
    public BackupFileRules Rules { get; } = new(FileCopyMode.OneObjectPerFile);

    public async IAsyncEnumerable<BackupFile> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT key FROM attachment WHERE NOT deleted ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            yield return new BackupFile(reader.GetString(0));
        }
    }

    public async IAsyncEnumerable<string> ListDeletedAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT key FROM attachment WHERE deleted ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            yield return reader.GetString(0);
        }
    }

    public async Task<BackupFileContent?> OpenAsync(string key, CancellationToken cancellationToken)
    {
        await gate.PassAsync(key, cancellationToken);
        // Carries on whatever it is told, as a source that doesn't watch the token does: stopping is the package's part.
        await using var command = database.CreateCommand("SELECT content_type FROM attachment WHERE key = $1");
        command.Parameters.AddWithValue(key);
        var path = Path.Combine(folder.Path, key);
        return await command.ExecuteScalarAsync(CancellationToken.None) is string contentType && File.Exists(path)
            ? new BackupFileContent(File.OpenRead(path), contentType)
            : null;
    }
}
