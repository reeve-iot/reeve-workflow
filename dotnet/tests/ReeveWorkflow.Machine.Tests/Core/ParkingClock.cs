using Microsoft.Extensions.Time.Testing;
using ReeveWorkflow.Machine.Testing;

namespace ReeveWorkflow.Machine.Tests.Core;

internal sealed class ParkingClock(FakeTimeProvider inner) : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<Entry> timers = [];
    private TaskCompletionSource changed = NewSignal();

    public Task Changed
    {
        get
        {
            lock (gate)
                return changed.Task;
        }
    }

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var entry = new Entry(this, state is CancellationTokenSource, period);
        entry.Inner = inner.CreateTimer(
            timerState =>
            {
                entry.Fired();
                callback(timerState);
            },
            state, dueTime, period);
        entry.Due = DueFrom(dueTime);
        lock (gate)
            timers.Add(entry);
        Notify();
        return entry;
    }

    public DateTimeOffset? NextDue(bool waitsOnly)
    {
        lock (gate)
        {
            timers.RemoveAll(timer => timer.Disposed);
            return timers.Where(timer => timer.Due is not null && (!waitsOnly || !timer.Deadline)).Select(timer => timer.Due).Min();
        }
    }

    public void AdvanceTo(DateTimeOffset due)
    {
        var distance = due - inner.GetUtcNow();
        inner.Advance(distance > TimeSpan.Zero ? distance : TimeSpan.Zero);
    }

    private DateTimeOffset? DueFrom(TimeSpan dueTime) => dueTime == Timeout.InfiniteTimeSpan ? null : inner.GetUtcNow() + dueTime;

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

    private sealed class Entry(ParkingClock owner, bool deadline, TimeSpan period) : ITimer
    {
        private DateTimeOffset? due;
        private bool disposed;
        private TimeSpan period = period;

        public ITimer Inner { get; set; } = null!;

        public bool Deadline => deadline;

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
            period = newPeriod;
            Due = owner.DueFrom(dueTime);
            var changedOk = Inner.Change(dueTime, newPeriod);
            owner.Notify();
            return changedOk;
        }

        public void Fired()
        {
            Due = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : owner.DueFrom(period);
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
