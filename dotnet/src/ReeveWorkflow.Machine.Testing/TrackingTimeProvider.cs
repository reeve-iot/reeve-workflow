using Microsoft.Extensions.Time.Testing;

namespace ReeveWorkflow.Machine.Testing;

internal sealed class TrackingTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private readonly object gate = new();
    private readonly List<TrackedTimer> timers = [];
    private int version;

    public int Version
    {
        get
        {
            lock (gate)
                return version;
        }
    }

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var tracked = new TrackedTimer(this, dueTime, period);
        tracked.Inner = inner.CreateTimer(
            timerState =>
            {
                tracked.Fired();
                callback(timerState);
            },
            state, dueTime, period);
        lock (gate)
        {
            timers.Add(tracked);
            version++;
        }

        return tracked;
    }

    public DateTimeOffset? NextDue()
    {
        lock (gate)
        {
            timers.RemoveAll(timer => timer.Finished);
            return timers.Select(timer => timer.DueAt).Where(due => due is not null).Min();
        }
    }

    private DateTimeOffset? DueFrom(TimeSpan dueTime) =>
        dueTime == Timeout.InfiniteTimeSpan ? null : inner.GetUtcNow() + dueTime;

    private void Touched()
    {
        lock (gate)
            version++;
    }

    private sealed class TrackedTimer(TrackingTimeProvider owner, TimeSpan dueTime, TimeSpan period) : ITimer
    {
        private bool disposed;

        public ITimer Inner { get; set; } = null!;

        public DateTimeOffset? DueAt { get; private set; } = owner.DueFrom(dueTime);

        private TimeSpan Period { get; set; } = period;

        public bool Finished => disposed || DueAt is null;

        public bool Change(TimeSpan newDueTime, TimeSpan newPeriod)
        {
            DueAt = owner.DueFrom(newDueTime);
            Period = newPeriod;
            owner.Touched();
            return Inner.Change(newDueTime, newPeriod);
        }

        public void Fired() => DueAt = Period == Timeout.InfiniteTimeSpan || Period == TimeSpan.Zero ? null : owner.DueFrom(Period);

        public void Dispose()
        {
            disposed = true;
            Inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
