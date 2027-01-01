namespace ShipLean.Backups;

// The app brings its own SQLite.
internal static class SqliteLibrary
{
    // 3.28.0, the first release whose VACUUM INTO keeps the rowids of every table
    // (https://www.sqlite.org/src/info/13a0ea6466b051ea).
    private const int Needed = 3028000;

    public static void Require(int versionNumber)
    {
        if (versionNumber < Needed)
        {
            var version = $"{versionNumber / 1000000}.{versionNumber / 1000 % 1000}.{versionNumber % 1000}";
            throw new DatabaseCopyException($"Copying a SQLite database needs SQLite 3.28.0 or later, and this app uses {version}.");
        }
    }
}
