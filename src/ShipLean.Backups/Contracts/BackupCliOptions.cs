using Microsoft.Extensions.Configuration;

namespace ShipLean.Backups;

// OpenTarget may throw FormatException, ArgumentException or InvalidOperationException for bad settings; its message must
// name the setting and not its value. TargetSettings ("SHIPLEAN_BLOB_*") is printed in the usage text. FilesMode is the
// Mode of the app's file source, or OneObjectPerFile without one: with InRunArchive, copies left from before an app moved
// its files into the archive are not restored in place of the newer files in there.
public sealed record BackupCliOptions(
    BackupsOptions Options, Func<IConfiguration, IBackupFileTarget> OpenTarget, string TargetSettings, FileCopyMode FilesMode);
