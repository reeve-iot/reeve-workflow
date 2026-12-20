namespace ReeveWorkflow.Machine.Testing;

internal sealed record ParkingTimers(DateTimeOffset? Earliest, TimerKind? EarliestKind, bool EngineWaitPending, bool BlockWaitPending, int BlockTimersLive);

internal sealed class ParkingClock(TrackingTimeProvider tracking) : TimeProvider
{
    private readonly Lock gate = new();
    private readonly List<TimeSpan> advances = [];
    private readonly TimeProvider view = tracking.EngineView;
    private readonly DateTimeOffset start = tracking.Fake.GetUtcNow();

    public TrackingTimeProvider Tracking => tracking;

    public Task Changed => tracking.Changed;

    public IReadOnlyList<TimeSpan> Advances
    {
        get
        {
            lock (gate)
                return [.. advances];
        }
    }

    public override DateTimeOffset GetUtcNow() => tracking.Fake.GetUtcNow();

    public override long GetTimestamp() => tracking.Fake.GetTimestamp();

    public override long TimestampFrequency => tracking.Fake.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => tracking.Fake.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        view.CreateTimer(callback, state, dueTime, period);

    public ParkingTimers Pending()
    {
        var picture = tracking.Picture();
        return new ParkingTimers(picture.Earliest, picture.EarliestKind, picture.EngineWaitPending, picture.BlockWaitPending, picture.BlockTimersLive);
    }

    public void AdvanceTo(DateTimeOffset due)
    {
        var now = tracking.Fake.GetUtcNow();
        var distance = due - now;
        if (distance <= TimeSpan.Zero)
            throw new MachineDriverException(
                MachineDriverRules.LeftThePump,
                $"The driver was asked to move the clock to {due:O}, which is not ahead of {now:O}: a timer recorded as due then has not fired, most likely because it was created or changed on another thread while the clock moved. Moving by nothing would spin, so the run is refused.");
        lock (gate)
            advances.Add(due - start);
        tracking.Fake.Advance(distance);
    }
}
