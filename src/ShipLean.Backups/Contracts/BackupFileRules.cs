namespace ShipLean.Backups;

// Mode InRunArchive ignores the rest, except Unreadable. RemoveUnusedGenerations needs CopyAgain: with KeepOldCopies an old generation still
// holds the only copy, so the constructor refuses that pair.
public sealed record BackupFileRules
{
    public BackupFileRules(
        FileCopyMode mode, bool versioned = false, NewPassphraseRule newPassphrase = NewPassphraseRule.CopyAgain,
        bool removeUnusedGenerations = false, UnreadableFileRule unreadable = UnreadableFileRule.FailRun)
    {
        if (removeUnusedGenerations && newPassphrase == NewPassphraseRule.KeepOldCopies)
        {
            throw new ArgumentException("Old copies can't be both kept and removed.", nameof(removeUnusedGenerations));
        }

        (Mode, Versioned, NewPassphrase, RemoveUnusedGenerations, Unreadable) = (mode, versioned, newPassphrase, removeUnusedGenerations, unreadable);
    }

    public FileCopyMode Mode { get; }
    public bool Versioned { get; }
    public NewPassphraseRule NewPassphrase { get; }
    public bool RemoveUnusedGenerations { get; }
    public UnreadableFileRule Unreadable { get; }
}
