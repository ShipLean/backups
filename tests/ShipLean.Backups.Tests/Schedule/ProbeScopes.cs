using Microsoft.Extensions.DependencyInjection;
using ShipLean.Backups.Testing.Runs;

namespace ShipLean.Backups.Tests.Schedule;

// The worker's scope factory, by hand: each scope holds one ProbeJob, which it disposes with the scope.
public sealed class ProbeScopes(JobProbe probe, InMemoryBackupRunStore store, TimeProvider clock) : IServiceScopeFactory
{
    public IServiceScope CreateScope() => new ProbeScope(new ProbeJob(probe, store, clock));
}
