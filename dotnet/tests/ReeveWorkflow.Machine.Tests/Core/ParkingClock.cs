using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed record ParkingTimers(DateTimeOffset? Earliest, bool WaitPending);

internal sealed class ParkingClock(FakeTimeProvider inner) : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<Entry> timers = [];
    private readonly List<TimeSpan> advances = [];
    private readonly DateTimeOffset start = inner.GetUtcNow();
    private TaskCompletionSource changed = NewSignal();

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

    public ParkingTimers Pending()
    {
        lock (gate)
        {
            timers.RemoveAll(timer => timer.Disposed);
            var due = timers.Where(timer => timer.Due is not null && !timer.Periodic).ToList();
            return new ParkingTimers(due.Select(timer => timer.Due).Min(), due.Any(timer => !timer.Deadline));
        }
    }

    public const string ClockNotBehindTheTimer = "real_engine_clock_not_behind_the_timer";

    public void AdvanceTo(DateTimeOffset due)
    {
        var distance = due - inner.GetUtcNow();
        if (distance <= TimeSpan.Zero)
            throw new MachineDriverException(
                ClockNotBehindTheTimer,
                $"The driver was asked to move the clock to {due:O}, which is not ahead of {inner.GetUtcNow():O}: a timer recorded as due then has not fired, most likely because it was created or changed on another thread while the clock moved. Moving by nothing would spin, so the run is refused.");
        lock (gate)
            advances.Add(due - start);
        inner.Advance(distance);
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
