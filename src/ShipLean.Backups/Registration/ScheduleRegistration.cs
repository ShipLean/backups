namespace ShipLean.Backups.Registration;

internal static class ScheduleRegistration
{
    public static void Add(BackupsBuilder builder)
    {
        // TODO: register what both ways of starting runs need.
    }

    public static void UseInProcessRuns(BackupsBuilder builder)
    {
        // TODO: register the in-process trigger, the worker and the schedule.
    }

    public static void UseQueuedRuns(BackupsBuilder builder, bool runsJobs)
    {
        // TODO: register the queued trigger and, when runsJobs, the schedule, the worker and the poller.
    }
}
