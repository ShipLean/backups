namespace ShipLean.Backups.Tests.Job;

// A file source that lists what a test says, also twice, and opens what it says.
internal sealed class JobSource(BackupFileRules rules, params string[] keys) : IBackupFileSource
{
    public BackupFileRules Rules => rules;

    public Func<string, BackupFileContent?> Open { get; set; } =
        key => new BackupFileContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"content of {key}")), "text/plain");

    public IAsyncEnumerable<BackupFile> ListAsync(CancellationToken cancellationToken) => keys.Select(key => new BackupFile(key)).ToAsyncEnumerable();

    public IAsyncEnumerable<string> ListDeletedAsync(CancellationToken cancellationToken) => AsyncEnumerable.Empty<string>();

    public Task<BackupFileContent?> OpenAsync(string key, CancellationToken cancellationToken) => Task.FromResult(Open(key));
}
