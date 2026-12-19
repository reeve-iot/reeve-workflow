using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed class ParkingClock(FakeTimeProvider inner) : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<Entry> timers = [];
    private readonly List<TimeSpan> advances = [];
    private readonly DateTimeOffset start = inner.GetUtcNow();
    private TaskCompletionSource changed = NewSignal();
    private Thread? pumping;
    private string? escape;

    public Task Changed
    {
        get
        {
            lock (gate)
                return changed.Task;
        }
    }

    public IReadOnlyList<TimeSpan> Advances
    {
        get
        {
            lock (gate)
                return [.. advances];
        }
    }

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Watch("a timer was created");
        var entry = new Entry(this, state is CancellationTokenSource, period) { Due = DueFrom(dueTime) };
        lock (gate)
            timers.Add(entry);
        entry.Inner = inner.CreateTimer(
            timerState =>
            {
                entry.Fired();
                callback(timerState);
            },
            state, dueTime, period);
        Notify();
        return entry;
    }

    public T Pump<T>(Func<T> work)
    {
        lock (gate)
            pumping = Thread.CurrentThread;
        try
        {
            return work();
        }
        finally
        {
            lock (gate)
                pumping = null;
        }
    }

    public void Watch(string what)
    {
        lock (gate)
        {
            if (pumping != Thread.CurrentThread)
                escape ??= what;
        }
    }

    public void RefuseEscape()
    {
        string? seen;
        lock (gate)
            seen = escape;
        if (seen is not null)
            throw new MachineDriverException(
                MachineDriverRules.LeftThePump,
                $"The real engine left the driver's thread: {seen} on another thread while the driver was not moving the clock, so a move of the clock could overlap a running step.");
    }

    public DateTimeOffset? NextDue(bool waitsOnly)
    {
        lock (gate)
        {
            timers.RemoveAll(timer => timer.Disposed);
            return timers.Where(timer => timer.Due is not null && !timer.Periodic && (!waitsOnly || !timer.Deadline)).Select(timer => timer.Due).Min();
        }
    }

    public void AdvanceTo(DateTimeOffset due)
    {
        lock (gate)
            advances.Add(due - start);
        Pump(() =>
        {
            var distance = due - inner.GetUtcNow();
            inner.Advance(distance > TimeSpan.Zero ? distance : TimeSpan.Zero);
            return true;
        });
    }

    private DateTimeOffset? DueFrom(TimeSpan dueTime) => dueTime == Timeout.InfiniteTimeSpan ? null : inner.GetUtcNow() + dueTime;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool Repeats(TimeSpan period) => period != Timeout.InfiniteTimeSpan && period != TimeSpan.Zero;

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

    private sealed class Entry(ParkingClock owner, bool deadline, TimeSpan period) : ITimer
    {
        private DateTimeOffset? due;
        private bool disposed;
        private TimeSpan period = period;

        public ITimer Inner { get; set; } = null!;

        public bool Deadline => deadline;

        public bool Periodic
        {
            get
            {
                lock (owner.gate)
                    return Repeats(period);
            }
        }

        public DateTimeOffset? Due
        {
            get
            {
                lock (owner.gate)
                    return due;
            }
            set
            {
                lock (owner.gate)
                    due = value;
            }
        }

        public bool Disposed
        {
            get
            {
                lock (owner.gate)
                    return disposed;
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
        {
            owner.Watch("a timer was changed");
            var next = owner.DueFrom(dueTime);
            lock (owner.gate)
            {
                period = newPeriod;
                due = next;
            }

            var changedOk = Inner.Change(dueTime, newPeriod);
            owner.Notify();
            return changedOk;
        }

        public void Fired()
        {
            var now = owner.GetUtcNow();
            lock (owner.gate)
                due = Repeats(period) ? now + period : null;
            owner.Notify();
        }

        public void Dispose()
        {
            owner.Watch("a timer was disposed");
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
