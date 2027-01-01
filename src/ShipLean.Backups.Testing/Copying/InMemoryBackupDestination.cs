using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace ShipLean.Backups.Testing.Copying;

// A dictionary-backed IBackupDestination for tests. Fail(step) makes that step fail from then on, in calls and in the
// probe, until StopFailing(step): write fails PutAsync, read fails ExistsAsync and ListAsync, delete fails DeleteAsync. Steps add up, so
// failing all three makes a destination nothing works on. Disposing it does nothing.
public sealed class InMemoryBackupDestination : IBackupDestination
{
    private static readonly string[] Steps = [BackupProbeResult.WriteStep, BackupProbeResult.ReadStep, BackupProbeResult.DeleteStep];

    private readonly ConcurrentDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _failing = new(StringComparer.Ordinal);

    // BackupProbeResult.WriteStep, ReadStep or DeleteStep.
    public void Fail(string step)
    {
        CheckStepName(step);
        _failing[step] = true;
    }

    // Lets the step work again.
    public void StopFailing(string step)
    {
        CheckStepName(step);
        _failing.TryRemove(step, out _);
    }

    // The bytes stored at key; KeyNotFoundException when it holds nothing.
    public byte[] Read(string key) => _objects[key];

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Check(BackupProbeResult.WriteStep, key);
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        _objects[key] = buffer.ToArray();
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Check(BackupProbeResult.ReadStep, key);
        return Task.FromResult(_objects.ContainsKey(key));
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Check(BackupProbeResult.DeleteStep, key);
        _objects.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<BackupObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Check(BackupProbeResult.ReadStep, prefix);
        foreach (var (key, bytes) in _objects.ToArray().Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new BackupObject(key, bytes.Length);
        }
    }

    public async Task<BackupProbeResult> ProbeAsync(CancellationToken cancellationToken)
    {
        var key = $".memory-probe-{Guid.NewGuid():N}";
        foreach (var step in Steps)
        {
            try
            {
                if (step == BackupProbeResult.WriteStep)
                {
                    await PutAsync(key, new MemoryStream([1, 2, 3]), cancellationToken);
                }
                else if (step == BackupProbeResult.ReadStep)
                {
                    if (!await ExistsAsync(key, cancellationToken))
                    {
                        return await FailedProbeAsync(key, step, "The test object was not there after writing it.", cancellationToken);
                    }
                }
                else
                {
                    await DeleteAsync(key, cancellationToken);
                }
            }
            catch (BackupDestinationException e)
            {
                return await FailedProbeAsync(key, step, e.Message, cancellationToken);
            }
        }

        return new BackupProbeResult(true, null, "Wrote, read and deleted a test object.");
    }

    // The test object is not left behind when it can still be deleted.
    private async Task<BackupProbeResult> FailedProbeAsync(string key, string step, string message, CancellationToken cancellationToken)
    {
        if (step == BackupProbeResult.ReadStep)
        {
            try
            {
                await DeleteAsync(key, cancellationToken);
            }
            catch (BackupDestinationException)
            {
                // The read failure is the result; a delete that fails too has nothing to add.
            }
        }

        return new BackupProbeResult(false, step, message);
    }

    private static void CheckStepName(string step)
    {
        if (!Steps.Contains(step, StringComparer.Ordinal))
        {
            throw new ArgumentOutOfRangeException(nameof(step), step, "Expected write, read or delete.");
        }
    }

    private void Check(string step, string key)
    {
        if (_failing.ContainsKey(step))
        {
            throw new BackupDestinationException($"The in-memory destination was told to fail at {step} ({key}).");
        }
    }
}
