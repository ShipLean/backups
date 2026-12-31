namespace ShipLean.Backups.Tests.Job;

// A database whose copy a test can script.
internal sealed class JobDatabase : IBackupDatabase
{
    public static readonly byte[] Content = "DATABASE-COPY"u8.ToArray();

    public string Extension => "dump";

    public Func<Stream, CancellationToken, Task> Copy { get; set; } = Plain;

    public Task CopyAsync(Stream output, CancellationToken cancellationToken) => Copy(output, cancellationToken);

    public void Recover() => Copy = Plain;

    private static async Task Plain(Stream output, CancellationToken cancellationToken) => await output.WriteAsync(Content, cancellationToken);
}
