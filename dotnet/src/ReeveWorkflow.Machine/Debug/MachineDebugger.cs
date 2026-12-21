using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace ReeveWorkflow.Machine;

/// <summary>A debugger for a run of the machine, as pure functions over <see cref="MachineDebugState"/>: no I/O, no clock, no state of its own and no thread. The driver holds the state next to the run image, serialises these calls with its loop,
/// schedules the wake of a pause and, when the run is cancelled, applies <see cref="Cancel"/> from its loop. A node is held before it runs, once per visit and not again for its own retries; nodes of a called workflow, nodes the machine only skips and the boundary nodes never pause, and no command changes a value.</summary>
[Experimental("RWMACHINE001")]
public static class MachineDebugger
{
    /// <summary>The size a snapshot cuts each output value to, the budget 1.x gives the values of a debug payload.</summary>
    public const int SnapshotValueBudgetBytes = 16_384;

    /// <summary>The first state of a run, stopping before the nodes whose ids are <paramref name="breakpointNodeIds"/>.</summary>
    /// <exception cref="ArgumentException">An id is null or empty.</exception>
    public static MachineDebugState Begin(IEnumerable<string> breakpointNodeIds) =>
        new(BreakpointsOf(breakpointNodeIds), MachineDebugStatus.Running, false, null, null, ImmutableDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>>.Empty);

    /// <summary>Replaces the breakpoints, in any status.</summary>
    /// <exception cref="ArgumentException">An id is null or empty.</exception>
    public static MachineDebugState SetBreakpoints(MachineDebugState state, IEnumerable<string> nodeIds)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state with { Breakpoints = BreakpointsOf(nodeIds) };
    }

    /// <summary>Asks whether the driver may act on <paramref name="action"/>, which <see cref="MachineCore.Decide"/> answered for <paramref name="image"/>. The driver asks for every action it is about to act on, and
    /// when the answer is <see cref="MachineDebugGate.Paused"/> it holds the run, leaves the image alone and arms one wake at <see cref="MachineDebugPause.WakeAt"/>; a command or that wake sets the run's "pass needed" flag and starts the loop if no pass is running, and the pass calls <see cref="MachineCore.Decide"/> and asks again. Every call on one run's state reads the stored state and stores its result with no await in between. When the answer is <see cref="MachineDebugGate.Abandoned"/> the loop applies <see cref="Cancel"/>
    /// to the image. A pause ends without the leaf running when the core moves past it, for the run's deadline or the deadline of a region.</summary>
    public static MachineDebugGate Gate(
        MachineProgram program, RunImage image, MachineAction action, MachineDebugState state, MachineDebugOptions options, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(options);
        if (action is Finished)
            return new MachineDebugGate.Proceed(state with { Status = MachineDebugStatus.Ended, Pause = null, Released = null });
        return state.Status switch
        {
            MachineDebugStatus.Paused => Held(program, image, action, state, options, now),
            MachineDebugStatus.Running => Running(program, image, action, state, options, now),
            _ => new MachineDebugGate.Proceed(state),
        };
    }

    /// <summary>Follows the events of one step. The outputs of each node that finished are kept, the last of each, masked and cut per value at <see cref="SnapshotValueBudgetBytes"/>, for the snapshot of a pause; a node of a called workflow is not
    /// kept, and the node that calls it is. When a node starts, the outputs of that node and of every node after it in program order are dropped, because they are from an earlier iteration, arm or region attempt. A <see cref="RunFinished"/>, whether or not
    /// the run is attempted again, ends the debugging: 1.x binds its debug session to the first attempt. The driver calls it with the events of every step, the start's too.</summary>
    public static MachineDebugState Observe(MachineDebugState state, MachineProgram program, IReadOnlyList<MachineEvent> events)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(events);
        var current = state;
        foreach (var observed in events)
        {
            if (current.Status == MachineDebugStatus.Ended)
                return current;
            current = observed switch
            {
                RunFinished => current with { Status = MachineDebugStatus.Ended, Pause = null, Released = null },
                NodeStarted started when !InsideCallee(program, started.Node) => current with { LastOutputs = Dropped(program, current.LastOutputs, program.LeafIndexOf(started.Node)) },
                NodeFinished { Outputs: not null } finished when !InsideCallee(program, finished.Node) => current with { LastOutputs = Stored(current.LastOutputs, finished) },
                _ => current,
            };
        }

        return current;
    }

    /// <summary>Applies a command and answers <see cref="MachineDebugCommandResult.Applied"/>, <see cref="MachineDebugCommandResult.CancelRun"/>, <see cref="MachineDebugCommandResult.WrongState"/> or <see cref="MachineDebugCommandResult.Expired"/>.
    /// <see cref="MachineDebugCommand.Step"/> and <see cref="MachineDebugCommand.Resume"/> are admitted while the run is paused and before its orphan deadline (<see cref="MachineDebugCommandResult.Expired"/> after it): the first lets the node run and holds the run at the next
    /// one, the second lets it run to the next breakpoint. <see cref="MachineDebugCommand.Kill"/> is the run's own cancel: it is admitted while the run is running or paused, also after the orphan deadline, and the answer is <see cref="MachineDebugCommandResult.CancelRun"/>, which tells the driver to
    /// cancel the run's token, which is linked into every leaf's token, and set the "pass needed" flag; the loop applies <see cref="Cancel"/>. Any command in <see cref="MachineDebugStatus.Ended"/> is <see cref="MachineDebugCommandResult.WrongState"/>, so a kill that races the last leaf can find the run finished.</summary>
    public static MachineDebugCommandResult Command(MachineDebugState state, MachineDebugCommand command, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Status == MachineDebugStatus.Ended)
            return new MachineDebugCommandResult.WrongState(state.Status);
        if (command == MachineDebugCommand.Kill)
            return new MachineDebugCommandResult.CancelRun(state with { Status = MachineDebugStatus.Ended, Pause = null, Released = null });
        if (state.Pause is not { } pause)
            return new MachineDebugCommandResult.WrongState(state.Status);
        if (now >= pause.OrphanDeadline)
            return new MachineDebugCommandResult.Expired(pause.OrphanDeadline);
        return new MachineDebugCommandResult.Applied(
            state with { Status = MachineDebugStatus.Running, SingleStep = command == MachineDebugCommand.Step, Pause = null, Released = pause.Node });
    }

    private static MachineDebugGate Held(
        MachineProgram program, RunImage image, MachineAction action, MachineDebugState state, MachineDebugOptions options, DateTimeOffset now)
    {
        var pause = state.Pause!;
        if (action is not InvokeLeaf invoke || invoke.Node != pause.Node)
            return Running(program, image, action, state with { Status = MachineDebugStatus.Running, Pause = null, Released = null }, options, now);
        if (now >= pause.OrphanDeadline)
            return new MachineDebugGate.Abandoned(state with { Status = MachineDebugStatus.Ended, Pause = null, Released = null });
        return new MachineDebugGate.Paused(state, pause, false);
    }

    private static MachineDebugGate Running(
        MachineProgram program, RunImage image, MachineAction action, MachineDebugState state, MachineDebugOptions options, DateTimeOffset now)
    {
        if (action is not InvokeLeaf invoke)
            return new MachineDebugGate.Proceed(state with { Released = null });
        if (invoke.Node == state.Released)
            return new MachineDebugGate.Proceed(state with { Released = null });
        if (!IsPausePoint(program, invoke) || !(state.SingleStep || state.Breakpoints.Contains(invoke.Node.NodeId)))
            return new MachineDebugGate.Proceed(state);
        var pause = PauseAt(program, image, invoke, state, options, now);
        return new MachineDebugGate.Paused(state with { Status = MachineDebugStatus.Paused, SingleStep = false, Pause = pause }, pause, true);
    }

    private static bool IsPausePoint(MachineProgram program, InvokeLeaf invoke) =>
        invoke.RetryAttempt == 0 && !invoke.Recovery && program.LeafOf(invoke.Node) is { Canvas.Callee: null };

    private static MachineDebugPause PauseAt(
        MachineProgram program, RunImage image, InvokeLeaf invoke, MachineDebugState state, MachineDebugOptions options, DateTimeOffset now)
    {
        var orphan = now + options.OrphanTimeout;
        var wake = image.Frames.OfType<RunImageRegionFrame>().Select(frame => frame.Deadline).Append(image.Clock.Deadline).Append(orphan).Min()!.Value;
        var outputs = Dropped(program, state.LastOutputs, program.LeafIndexOf(invoke.Node));
        return new MachineDebugPause(invoke.Node, invoke.BlockTypeId, now, orphan, wake, new MachineDebugSnapshot(invoke.Node, invoke.BlockTypeId, now, image.Clock.Attempt, outputs));
    }

    private static IReadOnlyDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>> Dropped(
        MachineProgram program, IReadOnlyDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>> outputs, int? from)
    {
        if (from is not { } index)
            return outputs;
        var stale = outputs.Keys.Where(node => program.LeafIndexOf(node) is { } at && at >= index).ToList();
        return stale.Count == 0 ? outputs : ((ImmutableDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>>)outputs).RemoveRange(stale);
    }

    private static IReadOnlyDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>> Stored(
        IReadOnlyDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>> outputs, NodeFinished finished)
    {
        var plain = finished.Outputs!.ToDictionary(output => output.Key, output => (object?)output.Value, StringComparer.Ordinal);
        var shown = MachineObserved.Cut(plain, SnapshotValueBudgetBytes) ?? ImmutableDictionary<string, JsonElement>.Empty;
        return ((ImmutableDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>>)outputs).SetItem(finished.Node, shown);
    }

    private static bool InsideCallee(MachineProgram program, MachineNodePath node)
    {
        var segments = node.Segments;
        for (var length = 1; length < segments.Count; length++)
        {
            if (program.IsCall(MachineNodePath.Of([.. segments.Take(length)])))
                return true;
        }

        return false;
    }

    private static ImmutableHashSet<string> BreakpointsOf(IEnumerable<string> nodeIds)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        var ids = nodeIds.ToList();
        if (ids.Any(string.IsNullOrEmpty))
            throw new ArgumentException("A breakpoint names a node, and no node id is empty.", nameof(nodeIds));
        return ids.ToImmutableHashSet(StringComparer.Ordinal);
    }
}
