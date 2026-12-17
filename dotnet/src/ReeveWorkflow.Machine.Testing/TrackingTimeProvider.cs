using Microsoft.Extensions.Time.Testing;

namespace ReeveWorkflow.Machine.Testing;

internal sealed class TrackingTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<TrackedTimer> timers = [];

    private volatile MachinePump? pump;

    public MachinePump? Pump
    {
        get => pump;
        set => pump = value;
    }

    public override DateTimeOffset GetUtcNow()
    {
        NotePump("the clock was read from another thread");
        return inner.GetUtcNow();
    }

    public override long GetTimestamp()
    {
        NotePump("the clock was read from another thread");
        return inner.GetTimestamp();
    }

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
            timers.Add(tracked);
        NotePump("a timer was created from another thread");
        return tracked;
    }

    public DateTimeOffset? NextDue()
    {
        lock (gate)
        {
            timers.RemoveAll(timer => timer.Disposed);
            return timers.Select(timer => timer.DueAt).Where(due => due is not null).Min();
        }
    }

    private DateTimeOffset? DueFrom(TimeSpan dueTime) =>
        dueTime == Timeout.InfiniteTimeSpan ? null : inner.GetUtcNow() + dueTime;

    private void NotePump(string how)
    {
        if (Pump is { OnOwnerThread: false } active)
            active.Escaped(how);
    }

    private sealed class TrackedTimer(TrackingTimeProvider owner, TimeSpan initialDueTime, TimeSpan initialPeriod) : ITimer
    {
        private bool disposed;

        public ITimer Inner { get; set; } = null!;

        public DateTimeOffset? DueAt { get; private set; } = owner.DueFrom(initialDueTime);

        private TimeSpan Period { get; set; } = initialPeriod;

        public bool Disposed => disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            DueAt = owner.DueFrom(dueTime);
            Period = period;
            owner.NotePump("a timer was changed from another thread");
            return Inner.Change(dueTime, period);
        }

        public void Fired() => DueAt = Period == Timeout.InfiniteTimeSpan || Period == TimeSpan.Zero ? null : owner.DueFrom(Period);

        public void Dispose()
        {
            owner.NotePump("a timer was disposed from another thread");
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
