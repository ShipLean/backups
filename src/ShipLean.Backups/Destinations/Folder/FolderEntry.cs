namespace ShipLean.Backups.Destinations.Folder;

// What is at one name in a folder. OtherCase is a name that differs from the one asked for only in case, on a file system
// that doesn't tell the two apart: to a destination it is another key's, so it is neither read, replaced nor deleted.
internal enum FolderEntry
{
    Missing,
    Folder,
    File,
    OtherCase,
}
