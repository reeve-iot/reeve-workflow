using Microsoft.Extensions.Time.Testing;

namespace ReeveWorkflow.Machine.Testing;

internal sealed class TrackingTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<TrackedTimer> timers = [];

    private volatile MachinePump? pump;
    private TaskCompletionSource changed = NewSignal();
    private AwaitedWindow? current;
    private AwaitedWindow? run;
    private int inFlight;
    private TimeProvider? runnerView;
    private TimeProvider? executorView;
    private TimeProvider? engineView;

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

    public Action? BetweenBeginAndRecord { get; set; }

    public Action<AwaitedRead>? BetweenReads { get; set; }

    public Action? BetweenParkAndAdvance { get; set; }

    public Action? BetweenSettleAndClose { get; set; }

    public Action? BeforeMovingTheClock { get; set; }

    public TimeProvider RunnerView => runnerView ??= new ViewOf(this, TimerOrigin.Runner);

    public TimeProvider ExecutorView => executorView ??= new ViewOf(this, TimerOrigin.Executor);

    public TimeProvider EngineView => engineView ??= new ViewOf(this, TimerOrigin.OneXEngine);

    public FakeTimeProvider Fake => inner;

    public TimerPicture Picture()
    {
        lock (gate)
        {
            timers.RemoveAll(timer => timer.Disposed);
            var live = timers.Where(timer => timer.DueAt is not null && !timer.Periodic).ToList();
            var earliest = live.MinBy(timer => timer.DueAt);
            return new TimerPicture(
                earliest?.DueAt, earliest?.Kind,
                live.Any(timer => timer.Origin == TimerOrigin.OneXEngine && timer.Kind == TimerKind.Wait),
                live.Any(timer => timer.Origin == TimerOrigin.Other && timer.Kind == TimerKind.Wait),
                live.Count(timer => timer.Origin == TimerOrigin.Other));
        }
    }

    public Task Changed
    {
        get
        {
            lock (gate)
                return changed.Task;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        CreateTracked(callback, state, dueTime, period, TimerOrigin.Other);

    public AwaitedWindow OpenWindow()
    {
        var window = new AwaitedWindow(this);
        lock (gate)
            current = window;
        Notify();
        return window;
    }

    public AwaitedWindow OpenRun()
    {
        var scope = new AwaitedWindow(this);
        lock (gate)
            run = scope;
        Notify();
        return scope;
    }

    public AwaitedState Look(AwaitedWindow window)
    {
        lock (gate)
        {
            return window.Recorded switch
            {
                { } timer => new AwaitedViolated(timer),
                null when inFlight > 0 => AwaitedUnsettled.Instance,
                null => AwaitedClean.Instance,
            };
        }
    }

    public async Task<AwaitedState> SettleAsync(AwaitedWindow window)
    {
        while (true)
        {
            var signal = Changed;
            switch (Look(window))
            {
                case AwaitedUnsettled:
                    await signal.ConfigureAwait(false);
                    break;
                case var settled:
                    return settled;
            }
        }
    }

    public TrackedTimerInfo? LiveOtherDueAtOrBefore(DateTimeOffset at)
    {
        lock (gate)
            return timers.Where(timer => timer.Origin == TimerOrigin.Other && timer.Live && timer.DueAt <= at).Select(timer => new TrackedTimerInfo(timer.Kind, timer.DueAt)).FirstOrDefault();
    }

    public AwaitedWalkView ViewOfWalk()
    {
        lock (gate)
        {
            if (inFlight > 0)
                return WalkRunning.Instance;
            var live = timers.Where(timer => timer.Origin == TimerOrigin.Executor && timer.Live).ToList();
            var wait = live.Where(timer => timer.Kind == TimerKind.Wait).MinBy(timer => timer.DueAt);
            if (wait is null)
                return WalkRunning.Instance;
            var at = wait.DueAt!.Value;
            return live.Where(timer => timer.Kind == TimerKind.Deadline && timer.DueAt <= at).Select(timer => timer.DueAt).Min() is { } deadline
                ? new WalkNeedsTimeout(at, deadline)
                : new WalkParked(at, wait, wait.Fires);
        }
    }

    public bool FiredSince(WalkParked parked)
    {
        lock (gate)
            return parked.Timer.Fires > parked.FiresSeen;
    }

    private ITimer CreateTracked(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period, TimerOrigin origin)
    {
        Begin();
        try
        {
            var tracked = new TrackedTimer(this, dueTime, period, state is CancellationTokenSource ? TimerKind.Deadline : TimerKind.Wait, origin);
            tracked.Inner = inner.CreateTimer(
                timerState =>
                {
                    tracked.Fired();
                    callback(timerState);
                },
                state, dueTime, period);
            lock (gate)
                timers.Add(tracked);
            BetweenBeginAndRecord?.Invoke();
            Violate(tracked, dueTime);
            NotePump("a timer was created from another thread");
            return tracked;
        }
        finally
        {
            End();
        }
    }

    private void Begin()
    {
        lock (gate)
            inFlight++;
    }

    private void End()
    {
        lock (gate)
            inFlight--;
        Notify();
    }

    private static bool Owned(TrackedTimer timer) => (timer.Origin, timer.Kind) switch
    {
        (TimerOrigin.Other, _) => false,
        (TimerOrigin.Runner, TimerKind.Wait) => false,
        _ => true,
    };

    private void Violate(TrackedTimer timer, TimeSpan dueTime)
    {
        if (Owned(timer) || dueTime == Timeout.InfiniteTimeSpan)
            return;
        var due = DueFrom(dueTime);
        lock (gate)
        {
            var target = current ?? run;
            if (target is not null)
                target.Recorded ??= new TrackedTimerInfo(timer.Kind, due);
        }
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

    internal void Closed(AwaitedWindow window)
    {
        lock (gate)
        {
            if (ReferenceEquals(current, window))
            {
                current = null;
                if (run is not null)
                    run.Recorded ??= window.Recorded;
            }

            if (ReferenceEquals(run, window))
                run = null;
        }

        Notify();
    }

    private sealed class ViewOf(TrackingTimeProvider owner, TimerOrigin origin) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => owner.GetUtcNow();

        public override long GetTimestamp() => owner.GetTimestamp();

        public override long TimestampFrequency => owner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => owner.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            owner.CreateTracked(callback, state, dueTime, period, origin);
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

    internal sealed class TrackedTimer(TrackingTimeProvider owner, TimeSpan initialDueTime, TimeSpan initialPeriod, TimerKind kind, TimerOrigin origin) : ITimer
    {
        private bool disposed;
        private int fires;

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

        public int Fires
        {
            get
            {
                lock (owner.gate)
                    return fires;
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

        public bool Periodic
        {
            get
            {
                lock (owner.gate)
                    return Period != Timeout.InfiniteTimeSpan && Period != TimeSpan.Zero;
            }
        }

        public TimerKind Kind => kind;

        public TimerOrigin Origin => origin;

        public bool Live => !Disposed && DueAt is not null;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            owner.Begin();
            try
            {
                var due = owner.DueFrom(dueTime);
                lock (owner.gate)
                {
                    dueAt = due;
                    Period = period;
                }

                owner.NotePump("a timer was changed from another thread");
                owner.BetweenBeginAndRecord?.Invoke();
                owner.Violate(this, dueTime);
                return Inner.Change(dueTime, period);
            }
            finally
            {
                owner.End();
            }
        }

        public void Fired()
        {
            var due = Period == Timeout.InfiniteTimeSpan || Period == TimeSpan.Zero ? null : owner.DueFrom(Period);
            lock (owner.gate)
            {
                dueAt = due;
                fires++;
            }

            owner.Notify();
        }

        public void Dispose()
        {
            owner.Begin();
            try
            {
                owner.NotePump("a timer was disposed from another thread");
                lock (owner.gate)
                    disposed = true;
                owner.BetweenBeginAndRecord?.Invoke();
                Inner.Dispose();
            }
            finally
            {
                owner.End();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
