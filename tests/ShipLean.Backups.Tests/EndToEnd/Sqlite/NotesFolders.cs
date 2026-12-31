namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// Where the app keeps everything on its one disk.
public sealed record NotesFolders(string Data)
{
    public string Database => Path.Combine(Data, NotesDatabase.FileName);
    public string Files => Path.Combine(Data, "files");
    public string Incoming => Path.Combine(Data, "incoming");
    public string Keys => Path.Combine(Data, "keys");
}
