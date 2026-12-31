namespace ShipLean.Backups;

// The files the app wants copied. It is only read after the database copy.
// ListDeletedAsync names keys whose copies must go: a key that is merely missing from ListAsync keeps its copy. The app
// goes on naming a deleted key on every run, since a delete that failed is only tried again if the key is named again.
// A key in both lists is a key in use, and its copies stay. A source without versions never uses a deleted key again.
// The bucket holds the newest version of a file, not its history: an older database restored later gets that version. Only
// with CopyAgain can an older generation still hold an older one, until that generation goes as a whole.
// With InRunArchive a key holds no line feed, which an archive can't store. A key that is listed twice is copied once.
// OpenAsync is called while ListAsync is still being read, and files are uploaded in between, so a source gives the two
// a connection each and holds no lock or transaction that a long upload would keep open.
public interface IBackupFileSource
{
    BackupFileRules Rules { get; }
    IAsyncEnumerable<BackupFile> ListAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<string> ListDeletedAsync(CancellationToken cancellationToken);
    Task<BackupFileContent?> OpenAsync(string key, CancellationToken cancellationToken);
}
