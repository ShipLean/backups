using Microsoft.Extensions.Configuration;
using ShipLean.Backups.Registration;

namespace ShipLean.Backups.Cli;

// The restore commands an app offers from its own image (`decrypt-backup`, `restore-blobs`). The app hands them the
// arguments before it builds its host, so they never start it: configuration is the only source of settings, and the
// store to restore into comes from BackupCliOptions.OpenTarget. The passphrase comes from <SettingsPrefix>PASSPHRASE,
// else one line of input. Exit codes: 0 ok, 1 wrong passphrase, damaged file, store error or stopped (the message
// names the file, never the passphrase), 2 usage.
public static class BackupCli
{
    public static bool Handles(string verb) => verb is "decrypt-backup" or "restore-blobs";

    public static Task<int> RunAsync(
        IReadOnlyList<string> args, TextReader input, TextWriter output, TextWriter error, IConfiguration configuration, BackupCliOptions options) =>
        BackupCliRunner.RunAsync(
            args, input, output, error, configuration, options, CipherRegistration.Create(options.Options), CancellationToken.None);
}
