namespace ShipLean.Backups.Registration;

internal static class CipherRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        // TODO: register the SLBK1 IBackupCipher.
    }

    // For the restore commands, which build no container.
    // TODO: return the SLBK1 cipher.
    public static IBackupCipher Create() => throw new NotImplementedException("The cipher is not built yet.");
}
