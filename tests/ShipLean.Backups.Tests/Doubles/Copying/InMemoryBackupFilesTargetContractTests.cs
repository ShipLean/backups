using ShipLean.Backups.Testing.Copying;

namespace ShipLean.Backups.Tests.Doubles.Copying;

public class InMemoryBackupFilesTargetContractTests : BackupFileTargetContract
{
    protected override IBackupFileTarget Create() => new InMemoryBackupFiles(new BackupFileRules(FileCopyMode.OneObjectPerFile));

    protected override Task<BackupFileContent?> ReadAsync(IBackupFileTarget target, string key) =>
        ((InMemoryBackupFiles)target).OpenAsync(key, CancellationToken.None);
}
