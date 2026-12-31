namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// The app's settings page: what was saved last.
public sealed class NotesSettings
{
    public const string FirstPassphrase = "first passphrase of the notes app";

    public BackupConfig Saved { get; private set; } = null!;

    public void Save(string folder, string passphrase = FirstPassphrase, int generation = 1) =>
        Saved = new BackupConfig(
            false, new BackupDestinationConfig(BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig(folder)),
            "0 3 * * *", 10, true, passphrase, generation, TimeProvider.System.GetUtcNow());
}
