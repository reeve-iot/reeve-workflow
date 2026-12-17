using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine.Testing;

internal enum TimerKind
{
    Wait,
    Deadline,
}

internal enum TimerOrigin
{
    Other,
    Runner,
    Executor,
}

internal sealed record TrackedTimerInfo(TimerKind Kind, DateTimeOffset? DueAt);

internal sealed class AwaitedWindow(TrackingTimeProvider owner) : IDisposable
{
    public TrackedTimerInfo? Recorded { get; set; }

    public void Dispose() => owner.Closed(this);
}

internal readonly record struct AwaitedLook(TrackedTimerInfo? Violation, bool Settled);

internal abstract record AwaitedWalkView;

internal sealed record WalkRunning : AwaitedWalkView;

internal sealed record WalkNeedsTimeout(DateTimeOffset At, DateTimeOffset Deadline) : AwaitedWalkView;

internal sealed record WalkParked(DateTimeOffset At) : AwaitedWalkView;

internal static class MachineAwaited
{
    public static async Task<MachineInput> RunLeafAsync(
        MachineWorld world, MachineProcess process, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken)
    {
        var tracking = world.Tracking;
        var before = world.Clock.GetUtcNow();
        var what = $"The leaf '{invoke.Node}'";
        Task<MachineInput> leaf;
        using (var window = tracking.OpenWindow())
        {
            leaf = OffTheContext(() => process.Runner.RunAsync(process.Program, image, invoke, process.Services, cancellationToken));
            while (true)
            {
                var changed = tracking.Changed;
                var done = leaf.IsCompleted;
                tracking.BetweenReads?.Invoke(leaf);
                var look = tracking.Look(window);
                if (look.Violation is { } timer)
                    throw CreatedATimer(what, timer);
                if (done && look.Settled)
                    break;
                await Task.WhenAny(done ? changed : leaf, changed).ConfigureAwait(false);
            }
        }

        var result = await leaf.ConfigureAwait(false);
        return world.Clock.GetUtcNow() == before ? result : throw ClockMoved(what);
    }

    public static async Task<T> RunWalkAsync<T>(MachineWorld world, Func<Task<T>> start, string what)
    {
        var tracking = world.Tracking;
        var expected = world.Clock.GetUtcNow();
        Task<T> walk;
        using var window = tracking.OpenWindow();
        walk = OffTheContext(start);
        while (true)
        {
            var changed = tracking.Changed;
            var done = walk.IsCompleted;
            tracking.BetweenReads?.Invoke(walk);
            var look = tracking.Look(window);
            if (look.Violation is { } timer)
                throw CreatedATimer(what, timer);
            if (world.Clock.GetUtcNow() != expected)
                throw ClockMoved(what);
            if (done && look.Settled)
                return await walk.ConfigureAwait(false);
            if (done)
            {
                await changed.ConfigureAwait(false);
                continue;
            }

            switch (tracking.ViewOfWalk())
            {
                case WalkNeedsTimeout needs:
                    throw new MachineDriverException(
                        MachineDriverRules.AwaitedTimeoutNeeded,
                        $"{what} waits until {needs.At:O}, which reaches a timeout due at {needs.Deadline:O}. Awaited leaf mode never fires a timeout; run this program in pumped mode.");
                case WalkParked parked when parked.At > world.Clock.GetUtcNow():
                    RefuseToFireOtherTimers(world, what, parked.At);
                    world.Clock.SetUtcNow(parked.At);
                    expected = parked.At;
                    break;
                default:
                    await Task.WhenAny(walk, changed).ConfigureAwait(false);
                    break;
            }
        }
    }

    public static void RefuseToFireOtherTimers(MachineWorld world, string what, DateTimeOffset target)
    {
        if (world.Tracking.LiveOtherDueAtOrBefore(target) is { } timer)
        {
            throw new MachineDriverException(
                MachineDriverRules.AwaitedAdvanceFiresATimer,
                $"{what} waits until {target:O}, and advancing the clock there would fire a live timer of the world's clock due at {timer.DueAt:O} that the executor or runner did not create. Awaited leaf mode never fires a timer that belongs to anyone else.");
        }
    }

    public static void RefuseTimersOutsideALeaf(MachineWorld world, AwaitedWindow run)
    {
        if (world.Tracking.Look(run).Violation is { } timer)
        {
            throw new MachineDriverException(
                MachineDriverRules.AwaitedTimerOutsideALeaf,
                $"A timer of the world's clock due at {timer.DueAt:O} was created while the run was between leaves, which only work a leaf left behind can do. Awaited leaf mode refuses it because the clock moves between steps; a leaf must not leave background work that uses the world's clock.");
        }
    }

    public static void RefuseSuspendingBlocks(IWorkflowBlocks blocks, MachineProgram program)
    {
        foreach (var leaf in program.Instructions.OfType<MachineLeaf>())
        {
            if (blocks.Find(leaf.BlockTypeId) is { CanSuspend: true })
            {
                throw new MachineDriverException(
                    MachineDriverRules.AwaitedBlockCanSuspend,
                    $"The block '{leaf.BlockTypeId}' of node '{leaf.Node}' can suspend the run, which neither the machine nor awaited leaf mode on 1.x can hold. Run this program in pumped mode or without that block.");
            }
        }
    }

    public static MachineDriverException WaitReachesTheDeadline(string what, DateTimeOffset wakeAt, DateTimeOffset deadline) => new(
        MachineDriverRules.AwaitedTimeoutNeeded,
        $"{what} waits until {wakeAt:O}, which reaches the run's deadline at {deadline:O}. Awaited leaf mode never fires a timeout; run this program in pumped mode.");

    private static MachineDriverException ClockMoved(string what) => new(
        MachineDriverRules.AwaitedClockMoved,
        $"{what} moved the world's clock while it ran. In awaited leaf mode only the driver moves the clock, and only between steps.");

    private static MachineDriverException CreatedATimer(string what, TrackedTimerInfo timer) => new(
        MachineDriverRules.AwaitedLeafWaitsOnTheClock,
        $"{what} created a timer of the world's clock due at {timer.DueAt:O}. In awaited leaf mode the clock does not move while a leaf runs, so nothing that runs in a leaf may create a world timer with a due time, whether it waits on it or not. Give host services a TimeProvider that is not the world's for their own guards, or run this program in pumped mode.");

    private static T OffTheContext<T>(Func<T> start)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return start();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }
}
