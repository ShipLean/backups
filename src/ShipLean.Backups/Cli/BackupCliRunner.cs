using Microsoft.Extensions.Configuration;

namespace ShipLean.Backups.Cli;

// BackupCli with the cipher and a way to stop it given by the caller.
internal static class BackupCliRunner
{
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args, TextReader input, TextWriter output, TextWriter error, IConfiguration configuration,
        BackupCliOptions options, IBackupCipher cipher, CancellationToken cancellationToken)
    {
        var passphraseKey = $"{options.Options.SettingsPrefix}PASSPHRASE";
        var decrypt = args.Count > 0 && args[0] == "decrypt-backup";
        var (arguments, problem) = args.Count > 0 && BackupCli.Handles(args[0])
            ? CliOptions.Parse(args, takesOut: decrypt, takesOverwrite: !decrypt)
            : (null, "Unknown verb.");
        if (arguments is null)
        {
            await error.WriteLineAsync(problem);
            await error.WriteLineAsync(Usage(options, passphraseKey));
            return 2;
        }

        var passphrase = configuration[passphraseKey];
        if (string.IsNullOrEmpty(passphrase))
        {
            passphrase = await input.ReadLineAsync(cancellationToken);
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            await error.WriteLineAsync($"No passphrase: set {passphraseKey} or give one line on standard input.");
            return 2;
        }

        // Only from here: a read of standard input can't be cancelled, so until now Ctrl+C has to end the process.
        using var stop = new StopSignals(cancellationToken);
        try
        {
            return decrypt
                ? await new DecryptBackupVerb(cipher).RunAsync(arguments, passphrase, output, error, stop.Token)
                : await RestoreAsync(arguments, passphrase, output, error, configuration, options, cipher, stop.Token);
        }
        catch (OperationCanceledException) when (stop.Token.IsCancellationRequested)
        {
            await error.WriteLineAsync(decrypt
                ? "Stopped before the end. Files already reported as decrypted are whole; for the rest, run again with another --out."
                : "Stopped before the end. Run the command again without --overwrite: it skips what is in the store and restores the rest.");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync(ex.Message);
            await error.WriteLineAsync("Fix what the message names, then run the command again.");
            return 1;
        }
    }

    private static string Usage(BackupCliOptions options, string passphraseKey) => $"""
        Usage:
          decrypt-backup --in <file|folder> --out <file|folder>
          restore-blobs --in <folder of {options.Options.FilesName} .slbk objects, or a backup's .tar.slbk file> [--overwrite]
        The passphrase is read from {passphraseKey}, or from one line of standard input.
        restore-blobs puts into the blob store that {options.TargetSettings} select.
        --overwrite replaces files that are in the store already, newer ones included.
        With several passphrase generations, run restore-blobs once for each, newest first, without --overwrite.
        Download with the destination's folders kept: they tell restore-blobs which copy of a file is the newest.
        """;

    private static async Task<int> RestoreAsync(
        CliOptions arguments, string passphrase, TextWriter output, TextWriter error, IConfiguration configuration,
        BackupCliOptions options, IBackupCipher cipher, CancellationToken cancellationToken)
    {
        IBackupFileTarget target;
        try
        {
            target = options.OpenTarget(configuration);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        {
            // These come from parsing the target's settings; their messages name the setting, not its value.
            await error.WriteLineAsync($"blob store from {options.TargetSettings} could not be opened: {ex.GetType().Name}: {ex.Message}");
            await error.WriteLineAsync("Correct the setting and run the command again; nothing was restored.");
            return 1;
        }

        try
        {
            var tempFiles = new BackupTempFiles(options.Options, configuration, TimeProvider.System);
            return await new RestoreBlobsVerb(cipher, target, tempFiles, $"{options.Options.SettingsPrefix}TEMP", arguments.Overwrite, output, error)
                .RunAsync(arguments.In, passphrase, cancellationToken);
        }
        finally
        {
            if (target is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else if (target is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
