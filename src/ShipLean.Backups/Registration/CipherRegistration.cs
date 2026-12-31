using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ShipLean.Backups.Crypto;

namespace ShipLean.Backups.Registration;

internal static class CipherRegistration
{
    public static void Add(BackupsBuilder builder) => builder.Services.TryAddSingleton<IBackupCipher, AesGcmBackupCipher>();

    // For the restore commands, which build no container. The options give the name its messages use.
    public static IBackupCipher Create(BackupsOptions options) => new AesGcmBackupCipher(options);
}
