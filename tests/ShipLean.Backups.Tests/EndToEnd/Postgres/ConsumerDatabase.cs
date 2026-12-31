using System.Security.Cryptography;
using Npgsql;
using ShipLean.Backups.Tests.Support;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// What the app has on disk and on the servers: its database, its folder of files and the bucket it backs up to.
public sealed class ConsumerDatabase : IAsyncDisposable
{
    public const string FirstPassphrase = "first passphrase of the app";
    public const string SecondPassphrase = "second passphrase of the app";

    private const string Tables = """
        CREATE TABLE project (id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY, name text NOT NULL, settings jsonb, created_at timestamptz NOT NULL);
        CREATE TABLE work_item (id bigserial PRIMARY KEY, project_id int NOT NULL REFERENCES project, title text NOT NULL, tags text[], estimate numeric(10,2), thumbnail bytea);
        CREATE TABLE attachment (id serial PRIMARY KEY, work_item_id bigint REFERENCES work_item, key text NOT NULL UNIQUE, content_type text NOT NULL, deleted boolean NOT NULL DEFAULT false);
        CREATE TABLE session (id uuid PRIMARY KEY, token text NOT NULL);
        CREATE TABLE backup_settings (id int PRIMARY KEY, saved text NOT NULL);
        CREATE SEQUENCE ticket_number START 1000 INCREMENT 7;
        CREATE VIEW project_items AS SELECT p.name, count(w.id) AS items FROM project p LEFT JOIN work_item w ON w.project_id = p.id GROUP BY p.name;
        CREATE INDEX work_item_title ON work_item (lower(title));
        INSERT INTO project (name, settings, created_at) VALUES ('Backups', '{"nested":{"a":[1,2,null]},"text":"bản"}', '2026-03-01 12:34:56.123456+07'), ('résumé 备份 ''quoted''', NULL, '1969-12-31 23:59:59+00');
        INSERT INTO work_item (project_id, title, tags, estimate, thumbnail) VALUES (1, E'two\nlines\tand \\ slash', ARRAY['a,b', '', NULL], 12345.67, '\x00ff10'), (2, '', '{}', NULL, '\x');
        INSERT INTO work_item (project_id, title) SELECT 1, 'item ' || n FROM generate_series(1, 500) AS n;
        DELETE FROM work_item WHERE id = 502;
        INSERT INTO session VALUES (gen_random_uuid(), 'a-session-token');
        SELECT nextval('ticket_number'), nextval('ticket_number'), nextval('ticket_number');
        """;

    private ConsumerDatabase(string connectionString, S3DestinationConfig bucket)
    {
        ConnectionString = connectionString;
        Bucket = bucket;
        Data = NpgsqlDataSource.Create(connectionString);
        Folder = Directory.CreateTempSubdirectory("backups-e2e-");
    }

    public string ConnectionString { get; }

    public S3DestinationConfig Bucket { get; }

    public NpgsqlDataSource Data { get; }

    public DirectoryInfo Folder { get; }

    public string FilesFolder => Path.Combine(Folder.FullName, "files");

    public static async Task<ConsumerDatabase> CreateAsync()
    {
        var database = new ConsumerDatabase(await TestServers.NewDatabaseAsync(), await TestServers.NewBucketAsync("backups/e2e/"));
        Directory.CreateDirectory(database.FilesFolder);
        await database.ExecuteAsync(Tables);
        await database.ExecuteAsync(PostgresRunStore.Schema);
        await database.SaveSettingsAsync();
        return database;
    }

    public Task SaveSettingsAsync(
        string passphrase = FirstPassphrase, int generation = 1, int keep = 10, bool enabled = false, string cron = "0 3 * * *",
        DateTimeOffset? savedAt = null) =>
        AppSettings.SaveAsync(Data, new BackupConfig(
            enabled, new BackupDestinationConfig(BackupDestinationConfig.S3Provider, Bucket), cron, keep, true, passphrase, generation,
            savedAt ?? TimeProvider.System.GetUtcNow()));

    public async Task ExecuteAsync(string sql)
    {
        await using var command = Data.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    // A file as the app saves it, and the line a store that holds it gives.
    public async Task<string> AddFileAsync(string key, string contentType, byte[] bytes)
    {
        await using var command = Data.CreateCommand("INSERT INTO attachment (key, content_type) VALUES ($1, $2)");
        command.Parameters.AddWithValue(key);
        command.Parameters.AddWithValue(contentType);
        await command.ExecuteNonQueryAsync();
        return await WriteFileAsync(key, contentType, bytes);
    }

    public async Task<string> WriteFileAsync(string key, string contentType, byte[] bytes)
    {
        var path = Path.Combine(FilesFolder, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes);
        return FileLine.Of(key, contentType, bytes);
    }

    // Files of the awkward kinds: empty, large enough for a multipart upload, and keys and types outside ASCII.
    public async Task<IReadOnlyList<string>> AddFilesAsync() =>
    [
        await AddFileAsync("attachments/empty", "application/octet-stream", []),
        await AddFileAsync("attachments/large", "video/mp4", RandomNumberGenerator.GetBytes(20 * 1024 * 1024 + 17)),
        await AddFileAsync("attachments/note", "text/plain; charset=utf-8", "bản ghi"u8.ToArray()),
        await AddFileAsync("docs/deep/er/résumé +#% 备份.txt", "application/vnd.x+json; name=\"résumé\"", [1, 2, 3]),
    ];

    public async ValueTask DisposeAsync()
    {
        await Data.DisposeAsync();
        Folder.Delete(recursive: true);
    }
}
