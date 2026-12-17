using Microsoft.Extensions.Time.Testing;

namespace ReeveWorkflow.Machine.Testing;

internal sealed class TrackingTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<TrackedTimer> timers = [];

    private volatile MachinePump? pump;
    private TaskCompletionSource changed = NewSignal();
    private int windows;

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

    public TimeProvider RunnerView => new RunnerTimers(this);

    public Task Changed
    {
        get
        {
            lock (gate)
                return changed.Task;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        CreateTracked(callback, state, dueTime, period, false);

    public IDisposable OpenWindow()
    {
        lock (gate)
            windows++;
        Notify();
        return new Window(this);
    }

    public TrackedTimerInfo? LiveForeign()
    {
        lock (gate)
            return windows > 0 ? timers.Where(timer => timer.Foreign && timer.Live).Select(timer => timer.Info).FirstOrDefault() : null;
    }

    public AwaitedWalkView ViewOfWalk()
    {
        lock (gate)
        {
            if (windows > 0)
                return timers.Where(timer => timer.Foreign && timer.Live).Select(timer => timer.Info).FirstOrDefault() is { } foreign
                    ? new WalkLeafWaits(foreign)
                    : new WalkRunning();
            var live = timers.Where(timer => !timer.Foreign && timer.Live).ToList();
            var waits = live.Where(timer => timer.Kind == TimerKind.Wait).Select(timer => timer.DueAt!.Value).ToList();
            if (waits.Count == 0)
                return new WalkRunning();
            var at = waits.Min();
            return live.Where(timer => timer.Kind == TimerKind.Deadline && timer.DueAt <= at).Select(timer => timer.DueAt).Min() is { } deadline
                ? new WalkNeedsTimeout(at, deadline)
                : new WalkParked(at);
        }
    }

    private ITimer CreateTracked(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period, bool own)
    {
        bool foreign;
        lock (gate)
            foreign = !own && windows > 0;
        var tracked = new TrackedTimer(this, dueTime, period, state is CancellationTokenSource ? TimerKind.Deadline : TimerKind.Wait, foreign);
        lock (gate)
            timers.Add(tracked);

        tracked.Inner = inner.CreateTimer(
            timerState =>
            {
                tracked.Fired();
                callback(timerState);
            },
            state, dueTime, period);
        NotePump("a timer was created from another thread");
        Notify();
        return tracked;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Notify()
    {
        TaskCompletionSource previous;
        lock (gate)
        {
            previous = changed;
            changed = NewSignal();
        }

        previous.TrySetResult();
    }

    private sealed class Window(TrackingTimeProvider owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner.gate)
                owner.windows--;
            owner.Notify();
        }
    }

    private sealed class RunnerTimers(TrackingTimeProvider owner) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => owner.GetUtcNow();

        public override long GetTimestamp() => owner.GetTimestamp();

        public override long TimestampFrequency => owner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => owner.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            owner.CreateTracked(callback, state, dueTime, period, true);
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

    private sealed class TrackedTimer(TrackingTimeProvider owner, TimeSpan initialDueTime, TimeSpan initialPeriod, TimerKind kind, bool foreign) : ITimer
    {
        private bool disposed;

        public ITimer Inner { get; set; } = null!;

        private DateTimeOffset? dueAt = owner.DueFrom(initialDueTime);

        public DateTimeOffset? DueAt
        {
            get
            {
                lock (owner.gate)
                    return dueAt;
            }
        }

        private TimeSpan Period { get; set; } = initialPeriod;

        public bool Disposed
        {
            get
            {
                lock (owner.gate)
                    return disposed;
            }
        }

        public TimerKind Kind => kind;

        public bool Foreign => foreign;

        public bool Live => !Disposed && DueAt is not null;

        public TrackedTimerInfo Info => new(kind, DueAt);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var due = owner.DueFrom(dueTime);
            lock (owner.gate)
                dueAt = due;
            Period = period;
            owner.NotePump("a timer was changed from another thread");
            var changedNow = Inner.Change(dueTime, period);
            owner.Notify();
            return changedNow;
        }

        public void Fired()
        {
            var due = Period == Timeout.InfiniteTimeSpan || Period == TimeSpan.Zero ? null : owner.DueFrom(Period);
            lock (owner.gate)
                dueAt = due;
            owner.Notify();
        }

        public void Dispose()
        {
            owner.NotePump("a timer was disposed from another thread");
            lock (owner.gate)
                disposed = true;
            Inner.Dispose();
            owner.Notify();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
