using System.Text.Json;
using Npgsql;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// The app's settings row.
public sealed class AppSettings(NpgsqlDataSource database) : IBackupConfigReader
{
    public async Task<BackupConfig?> ReadAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT saved FROM backup_settings");
        return await command.ExecuteScalarAsync(cancellationToken) is string saved ? JsonSerializer.Deserialize<BackupConfig>(saved) : null;
    }

    public static async Task SaveAsync(NpgsqlDataSource database, BackupConfig config)
    {
        await using var command = database.CreateCommand(
            "INSERT INTO backup_settings (id, saved) VALUES (1, $1) ON CONFLICT (id) DO UPDATE SET saved = excluded.saved");
        command.Parameters.AddWithValue(JsonSerializer.Serialize(config));
        await command.ExecuteNonQueryAsync();
    }
}
