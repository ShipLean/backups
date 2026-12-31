using Microsoft.Extensions.Configuration;

namespace ShipLean.Backups;

// OpenTarget may throw FormatException, ArgumentException or InvalidOperationException for bad settings; its message must
// name the setting and not its value. TargetSettings ("SHIPLEAN_BLOB_*") is printed in the usage text.
public sealed record BackupCliOptions(BackupsOptions Options, Func<IConfiguration, IBackupFileTarget> OpenTarget, string TargetSettings);
