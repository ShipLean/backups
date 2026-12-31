using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace ShipLean.Backups.Testing.Copying;

// Files held in memory, as both the source a run copies from and the target a restore writes to. PutAsync adds or
// replaces a file, which is listed once its content has been read to the end. With versioned rules every put gets a
// version that sorts after the earlier ones. A deleted key stays named as deleted, also once it is put again: it is then
// in both lists.
public sealed class InMemoryBackupFiles(BackupFileRules rules) : IBackupFileSource, IBackupFileTarget
{
    private readonly ConcurrentDictionary<string, Stored> _files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _deleted = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _unreadable = new(StringComparer.Ordinal);
    private long _lastVersion;

    public BackupFileRules Rules => rules;

    // Removes the file and names its key as deleted from then on.
    public void Delete(string key)
    {
        _files.TryRemove(key, out _);
        _deleted[key] = true;
    }

    // The key stays listed, but OpenAsync gives nothing for it until it is put again.
    public void MakeUnreadable(string key) => _unreadable[key] = true;

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        var version = rules.Versioned ? Interlocked.Increment(ref _lastVersion).ToString("D19", CultureInfo.InvariantCulture) : null;
        _files[key] = new Stored(buffer.ToArray(), contentType, version);
        _unreadable.TryRemove(key, out _);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_files.ContainsKey(key));
    }

    public async IAsyncEnumerable<BackupFile> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var (key, file) in _files.ToArray().OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new BackupFile(key, file.Version);
        }
    }

    public async IAsyncEnumerable<string> ListDeletedAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var key in _deleted.Keys.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return key;
        }
    }

    public Task<BackupFileContent?> OpenAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var content = !_unreadable.ContainsKey(key) && _files.TryGetValue(key, out var file)
            ? new BackupFileContent(new MemoryStream(file.Bytes, writable: false), file.ContentType, file.Version)
            : null;
        return Task.FromResult(content);
    }

    private sealed record Stored(byte[] Bytes, string ContentType, string? Version);
}
