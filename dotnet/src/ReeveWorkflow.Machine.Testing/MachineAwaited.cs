using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace ReeveWorkflow.Machine.Testing;

internal enum TimerKind
{
    Wait,
    Deadline,
}

internal sealed record TrackedTimerInfo(TimerKind Kind, DateTimeOffset? DueAt);

internal abstract record AwaitedWalkView;

internal sealed record WalkRunning : AwaitedWalkView;

internal sealed record WalkLeafWaits(TrackedTimerInfo Timer) : AwaitedWalkView;

internal sealed record WalkNeedsTimeout(DateTimeOffset At, DateTimeOffset Deadline) : AwaitedWalkView;

internal sealed record WalkParked(DateTimeOffset At) : AwaitedWalkView;

internal static class MachineAwaited
{
    public static async Task<MachineInput> RunLeafAsync(
        MachineWorld world, MachineProcess process, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken)
    {
        var tracking = world.Tracking;
        var before = world.Clock.GetUtcNow();
        Task<MachineInput> leaf;
        using (tracking.OpenWindow())
        {
            leaf = OffTheContext(() => process.Runner.RunAsync(process.Program, image, invoke, process.Services, cancellationToken));
            while (true)
            {
                var changed = tracking.Changed;
                if (leaf.IsCompleted)
                    break;
                if (tracking.LiveForeign() is { } timer)
                    throw LeafWaitsOnTheClock($"The leaf '{invoke.Node}'", timer);
                await Task.WhenAny(leaf, changed).ConfigureAwait(false);
            }
        }

        var result = await leaf.ConfigureAwait(false);
        return world.Clock.GetUtcNow() == before ? result : throw ClockMoved($"The leaf '{invoke.Node}'");
    }

    public static async Task<T> RunWalkAsync<T>(MachineWorld world, Func<Task<T>> start, string what)
    {
        var tracking = world.Tracking;
        var expected = world.Clock.GetUtcNow();
        var walk = OffTheContext(start);
        while (true)
        {
            var changed = tracking.Changed;
            if (world.Clock.GetUtcNow() != expected)
                throw ClockMoved(what);
            if (walk.IsCompleted)
                return await walk.ConfigureAwait(false);
            switch (tracking.ViewOfWalk())
            {
                case WalkLeafWaits waits:
                    throw LeafWaitsOnTheClock(what, waits.Timer);
                case WalkNeedsTimeout needs:
                    throw new MachineDriverException(
                        MachineDriverRules.AwaitedTimeoutNeeded,
                        $"{what} waits until {needs.At:O}, which reaches a timeout due at {needs.Deadline:O}. Awaited leaf mode never fires a timeout; run this program in pumped mode.");
                case WalkParked parked when parked.At > world.Clock.GetUtcNow():
                    world.Clock.SetUtcNow(parked.At);
                    expected = parked.At;
                    break;
                default:
                    await Task.WhenAny(walk, changed).ConfigureAwait(false);
                    break;
            }
        }
    }

    public static MachineDriverException WaitReachesTheDeadline(string what, DateTimeOffset wakeAt, DateTimeOffset deadline) => new(
        MachineDriverRules.AwaitedTimeoutNeeded,
        $"{what} waits until {wakeAt:O}, which reaches the run's deadline at {deadline:O}. Awaited leaf mode never fires a timeout; run this program in pumped mode.");

    private static MachineDriverException ClockMoved(string what) => new(
        MachineDriverRules.AwaitedClockMoved,
        $"{what} moved the world's clock while it ran. In awaited leaf mode only the driver moves the clock, and only between steps.");

    private static MachineDriverException LeafWaitsOnTheClock(string what, TrackedTimerInfo timer) => new(
        MachineDriverRules.AwaitedLeafWaitsOnTheClock,
        $"{what} created a timer of the world's clock due at {timer.DueAt:O} that is still live while the leaf has not completed. In awaited leaf mode the clock does not move while a leaf runs, so a leaf that waits on it never ends. Do real work in the leaf, or run this program in pumped mode.");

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

internal sealed class TrackedBlocks(IWorkflowBlocks inner, TrackingTimeProvider tracking) : IWorkflowBlocks
{
    private readonly Dictionary<IWorkflowBlockFactory, IWorkflowBlockFactory> wrapped = [];

    public string Generation => inner.Generation;

    public IWorkflowBlockFactory? Find(string blockTypeId) => inner.Find(blockTypeId) is { } factory ? Wrap(factory) : null;

    public bool ContainsPrivilegedBlock(string? definitionJson) => inner.ContainsPrivilegedBlock(definitionJson);

    public bool ContainsPrivilegedBlock(IReadOnlySet<string> blockTypeIds) => inner.ContainsPrivilegedBlock(blockTypeIds);

    public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => [.. inner.GetAll().Select(Wrap)];

    private IWorkflowBlockFactory Wrap(IWorkflowBlockFactory factory)
    {
        if (factory.SubCanvasNames.Count > 0)
            return factory;
        lock (wrapped)
        {
            if (!wrapped.TryGetValue(factory, out var tracked))
                wrapped[factory] = tracked = new TrackedFactory(factory, tracking);
            return tracked;
        }
    }

    private sealed class TrackedFactory(IWorkflowBlockFactory inner, TrackingTimeProvider tracking) : IWorkflowBlockFactory
    {
        public string BlockTypeId => inner.BlockTypeId;

        public string DisplayName => inner.DisplayName;

        public string Description => inner.Description;

        public string Category => inner.Category;

        public IReadOnlyCollection<BlockPortDefinition> Inputs => inner.Inputs;

        public IReadOnlyCollection<BlockPortDefinition> Outputs => inner.Outputs;

        public bool HasDynamicPorts => inner.HasDynamicPorts;

        public bool SupportsDeclaredOutputs => inner.SupportsDeclaredOutputs;

        public bool DeclaredOutputsCollect => inner.DeclaredOutputsCollect;

        public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => inner.ConfigurationSchema;

        public IReadOnlyCollection<string> SubCanvasNames => inner.SubCanvasNames;

        public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName) => inner.GetSubCanvasInputs(subCanvasName);

        public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) => inner.GetSubCanvasOutputs(subCanvasName);

        public bool IsIdempotent => inner.IsIdempotent;

        public bool OnlyDrivesItsSubCanvases => inner.OnlyDrivesItsSubCanvases;

        public bool CanSuspend => inner.CanSuspend;

        public bool IsPrivileged => inner.IsPrivileged;

        public IReadOnlyList<WorkflowTypeParameter> TypeParameters => inner.TypeParameters;

        public string? Source => inner.Source;

        public bool PortsAreResolvedElsewhere => inner.PortsAreResolvedElsewhere;

        public string? RunsWorkflowFrom => inner.RunsWorkflowFrom;

        public IWorkflowBlockPlugin Create() => new TrackedPlugin(inner.Create(), tracking);
    }

    private sealed class TrackedPlugin(IWorkflowBlockPlugin inner, TrackingTimeProvider tracking) : IWorkflowBlockPlugin
    {
        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            using var running = tracking.OpenWindow();
            return await inner.ExecuteAsync(inputs, context, cancellationToken).ConfigureAwait(false);
        }
    }
}
