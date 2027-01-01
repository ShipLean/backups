using System.Diagnostics.Metrics;

namespace ShipLean.Backups.Job;

// <product>.backup.runs{outcome} on the app's meter: one per run that ended, outcome "succeeded" or "failed". The meter
// comes from the host's IMeterFactory, so the app's telemetry exports it.
internal sealed class BackupJobMetrics
{
    private readonly Counter<long> _runs;

    public BackupJobMetrics(IMeterFactory meters, BackupsOptions options)
        => _runs = meters.Create(options.MeterName).CreateCounter<long>(options.RunsInstrument, description: "Backup runs that ended, by outcome.");

    public void RunFinished(bool succeeded) =>
        _runs.Add(1, new KeyValuePair<string, object?>("outcome", succeeded ? "succeeded" : "failed"));
}
