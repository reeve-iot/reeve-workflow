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
}

internal sealed record TrackedTimerInfo(TimerKind Kind, DateTimeOffset? DueAt);

internal sealed class AwaitedWindow(TrackingTimeProvider owner) : IDisposable
{
    public TrackedTimerInfo? Recorded { get; set; }

    public void Dispose() => owner.Closed(this);
}

internal readonly record struct AwaitedRead(Task Work, bool Done, Task Changed);

internal abstract record AwaitedState;

internal sealed record AwaitedUnsettled : AwaitedState
{
    public static readonly AwaitedUnsettled Instance = new();
}

internal sealed record AwaitedClean : AwaitedState
{
    public static readonly AwaitedClean Instance = new();
}

internal sealed record AwaitedViolated(TrackedTimerInfo Timer) : AwaitedState;

internal static class MachineAwaited
{
    public static Task<MachineInput> RunLeafAsync(
        MachineWorld world, MachineProcess process, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken) =>
        RunAsync(world, $"The leaf '{invoke.Node}'", () => process.Runner.RunAsync(process.Program, image, invoke, process.Services, cancellationToken));

    public static async Task<T> RunAsync<T>(MachineWorld world, string what, Func<Task<T>> start)
    {
        var tracking = world.Tracking;
        var before = world.Clock.GetUtcNow();
        Task<T> leaf;
        using (var window = tracking.OpenWindow())
        {
            leaf = OffTheContext(start);
            await SettleAsync(tracking, leaf, window, what).ConfigureAwait(false);
            tracking.BetweenSettleAndClose?.Invoke();
        }

        var result = await leaf.ConfigureAwait(false);
        return world.Clock.GetUtcNow() == before ? result : throw ClockMoved(what);
    }

    private static async Task SettleAsync(TrackingTimeProvider tracking, Task leaf, AwaitedWindow window, string what)
    {
        while (true)
        {
            var changed = tracking.Changed;
            var done = leaf.IsCompleted;
            tracking.BetweenReads?.Invoke(new AwaitedRead(leaf, done, changed));
            switch (tracking.Look(window))
            {
                case AwaitedViolated violated:
                    throw CreatedATimer(what, violated.Timer);
                case AwaitedClean when done:
                    return;
            }

            await (done ? changed : Task.WhenAny(leaf, changed)).ConfigureAwait(false);
        }
    }

    public static void RefuseToFireOtherTimers(MachineWorld world, string what, DateTimeOffset target) =>
        RefuseToFireOtherTimers(world.Tracking, what, target);

    public static void RefuseToFireOtherTimers(TrackingTimeProvider tracking, string what, DateTimeOffset target)
    {
        if (tracking.LiveOtherDueAtOrBefore(target) is { } timer)
        {
            throw new MachineDriverException(
                MachineDriverRules.AwaitedAdvanceFiresATimer,
                $"{what} waits until {target:O}, and advancing the clock there would fire a live timer of the world's clock due at {timer.DueAt:O} that the leaf runner did not create. Awaited leaf mode never fires a timer that belongs to anyone else.");
        }
    }

    public static async Task BeforeMovingTheClockAsync(MachineWorld world, AwaitedWindow run, string what, DateTimeOffset target)
    {
        world.Tracking.BeforeMovingTheClock?.Invoke();
        await RefuseTimersOutsideALeafAsync(world, run).ConfigureAwait(false);
        RefuseToFireOtherTimers(world, what, target);
    }

    public static async Task RefuseTimersOutsideALeafAsync(MachineWorld world, AwaitedWindow run)
    {
        switch (await world.Tracking.SettleAsync(run).ConfigureAwait(false))
        {
            case AwaitedViolated violated:
                throw new MachineDriverException(
                    MachineDriverRules.AwaitedTimerOutsideALeaf,
                    $"A timer of the world's clock due at {violated.Timer.DueAt:O} was created while no leaf ran: between leaves, in the cut-anywhere harness between the cut and the resume. Work a leaf left running does that, and so does one of the world's factories (blocks, helpers, options, services) called while a process boots. Awaited leaf mode refuses it because the clock moves between steps; a leaf must not leave background work that uses the world's clock, and a factory must not create a timer of the world's clock with a due time.");
        }
    }

    public static void RefuseSuspendingBlocks(IWorkflowBlocks blocks, MachineProgram program)
    {
        foreach (var leaf in program.Instructions.OfType<MachineLeaf>().Where(leaf => !leaf.IsCall))
        {
            if (blocks.Find(leaf.BlockTypeId) is { CanSuspend: true } factory && factory.Create() is not Abstractions.IWorkflowLeafWaits)
            {
                throw new MachineDriverException(
                    MachineDriverRules.AwaitedBlockCanSuspend,
                    $"The block '{leaf.BlockTypeId}' of node '{leaf.Node}' can suspend the run without the leaf wait contract, which the machine cannot hold. Run this program in pumped mode or without that block.");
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
