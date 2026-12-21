using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace ReeveWorkflow.Machine;

/// <summary>Where a debugged run stands: <see cref="Running"/>, held at a node (<see cref="Paused"/>) or no longer debugged (<see cref="Ended"/>): it finished, or it was killed or abandoned and the driver cancels it.</summary>
[Experimental("RWMACHINE001")]
public enum MachineDebugStatus
{
    Running,
    Paused,
    Ended,
}

/// <summary>What a person at the debugger can ask of a paused or running run. There is no step into or step over, which a host maps to <see cref="Step"/>, and no command that changes a value.</summary>
[Experimental("RWMACHINE001")]
public enum MachineDebugCommand
{
    Step,
    Resume,
    Kill,
}

/// <summary>What a pause shows: the held node, when and in which run attempt, and the last outputs of the finished nodes of this walk as canonical JSON by port, by node path, masked and cut as 1.x cuts debug payloads
/// (<see cref="MachineDebugger.SnapshotValueBudgetBytes"/> per value). A node that runs after the held one in program order is left out: what it holds is from an earlier iteration, arm or region attempt. There are no inputs.
/// A host that sends the snapshot on applies its own cut to the whole.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineDebugSnapshot
{
    internal MachineDebugSnapshot(
        MachineNodePath node, string blockTypeId, DateTimeOffset since, int attempt, IReadOnlyDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>> outputs)
    {
        Node = node;
        BlockTypeId = blockTypeId;
        Since = since;
        Attempt = attempt;
        Outputs = outputs;
    }

    /// <summary>The held node.</summary>
    public MachineNodePath Node { get; }

    /// <summary>The block it runs.</summary>
    public string BlockTypeId { get; }

    /// <summary>The instant the run was held.</summary>
    public DateTimeOffset Since { get; }

    /// <summary>The run attempt, from 1.</summary>
    public int Attempt { get; }

    /// <summary>The outputs of the finished nodes by node path and port.</summary>
    public IReadOnlyDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>> Outputs { get; }
}

/// <summary>A hold at the node <see cref="Node"/>, which has not run. <see cref="OrphanDeadline"/> is when an unanswered pause ends the run; <see cref="WakeAt"/> is the earliest instant the pause must be looked at again,
/// which is that deadline or the deadline of the run or of a region, whichever comes first, because those keep running while the run is held.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineDebugPause
{
    internal MachineDebugPause(
        MachineNodePath node, string blockTypeId, DateTimeOffset since, DateTimeOffset orphanDeadline, DateTimeOffset wakeAt, MachineDebugSnapshot snapshot)
    {
        Node = node;
        BlockTypeId = blockTypeId;
        Since = since;
        OrphanDeadline = orphanDeadline;
        WakeAt = wakeAt;
        Snapshot = snapshot;
    }

    /// <summary>The held node.</summary>
    public MachineNodePath Node { get; }

    /// <summary>The block it runs.</summary>
    public string BlockTypeId { get; }

    /// <summary>The instant the run was held.</summary>
    public DateTimeOffset Since { get; }

    /// <summary>When the run is abandoned if no command has come.</summary>
    public DateTimeOffset OrphanDeadline { get; }

    /// <summary>The earliest instant the driver asks again.</summary>
    public DateTimeOffset WakeAt { get; }

    /// <summary>What the pause shows.</summary>
    public MachineDebugSnapshot Snapshot { get; }
}

/// <summary>What a debugger knows about one run: its breakpoints, whether it stops at the next node, where it is held, the leaf a command let go and what the finished nodes produced. It is a value that only <see cref="MachineDebugger"/> builds,
/// so a state is never inconsistent. The driver keeps it in memory next to the run image; it is not persisted, and a driver that loses it continues the run without a debugger.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineDebugState
{
    internal MachineDebugState(
        IReadOnlySet<string> breakpoints, MachineDebugStatus status, bool singleStep, MachineDebugPause? pause, MachineNodePath? released,
    IReadOnlyDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>> lastOutputs)
    {
        Breakpoints = breakpoints;
        Status = status;
        SingleStep = singleStep;
        Pause = pause;
        Released = released;
        LastOutputs = lastOutputs;
    }

    /// <summary>The ids of the nodes the run stops before.</summary>
    public IReadOnlySet<string> Breakpoints { get; internal init; }

    /// <summary>Where the run stands.</summary>
    public MachineDebugStatus Status { get; internal init; }

    /// <summary>Whether the run stops before the next node that can pause.</summary>
    public bool SingleStep { get; internal init; }

    /// <summary>The hold, while <see cref="Status"/> is <see cref="MachineDebugStatus.Paused"/>.</summary>
    public MachineDebugPause? Pause { get; internal init; }

    /// <summary>The leaf a command let go, which the next gate on it lets through.</summary>
    public MachineNodePath? Released { get; internal init; }

    /// <summary>The last outputs of the finished nodes, masked and cut, by node path and port.</summary>
    public IReadOnlyDictionary<MachineNodePath, IReadOnlyDictionary<string, JsonElement>> LastOutputs { get; internal init; }
}

/// <summary>What the driver does with an action after <see cref="MachineDebugger.Gate"/>: <see cref="Proceed"/>, <see cref="Paused"/> or <see cref="Abandoned"/>.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineDebugGate
{
    private MachineDebugGate()
    {
    }

    /// <summary>Act on the action as usual.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Proceed(MachineDebugState State) : MachineDebugGate;

    /// <summary>Do not act on the action: the run is held at <paramref name="Pause"/>. <paramref name="IsNew"/> is true at the first gate of this pause, which is when a driver announces it, and false when the same pause is gated again.
    /// Arm one wake at <see cref="MachineDebugPause.WakeAt"/>; a command or that wake sets the run's "pass needed" flag and starts the loop if no pass is running, and the pass calls <see cref="MachineCore.Decide"/> and then <see cref="MachineDebugger.Gate"/> again.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Paused(MachineDebugState State, MachineDebugPause Pause, bool IsNew) : MachineDebugGate;

    /// <summary>Do not act on the action: the pause was not answered within <see cref="MachineDebugOptions.OrphanTimeout"/>, so the loop applies <see cref="Cancel"/> and the run ends cancelled. The state is <see cref="MachineDebugStatus.Ended"/>.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Abandoned(MachineDebugState State) : MachineDebugGate;
}

/// <summary>What <see cref="MachineDebugger.Command"/> answers: <see cref="Applied"/> (a step or a resume released the held leaf), <see cref="CancelRun"/> (a kill: cancel the run's token), <see cref="WrongState"/> or <see cref="Expired"/>.</summary>
[Experimental("RWMACHINE001")]
public abstract record MachineDebugCommandResult
{
    private MachineDebugCommandResult()
    {
    }

    /// <summary>A <see cref="MachineDebugCommand.Step"/> or <see cref="MachineDebugCommand.Resume"/> took effect and <paramref name="State"/> is the new state. The command sets the run's "pass needed" flag and starts the loop if no pass is running, and the pass calls <see cref="MachineCore.Decide"/> and then <see cref="MachineDebugger.Gate"/>.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Applied(MachineDebugState State) : MachineDebugCommandResult;

    /// <summary>A <see cref="MachineDebugCommand.Kill"/> took effect: <paramref name="State"/> is <see cref="MachineDebugStatus.Ended"/> and the driver cancels the run's token, which is linked into the token of every leaf, and sets the "pass needed" flag. The loop applies <see cref="Cancel"/>, as for any other cancel of the run, and does not apply the result of a leaf that returns after it.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record CancelRun(MachineDebugState State) : MachineDebugCommandResult;

    /// <summary>The run is in <paramref name="Status"/>, which does not admit the command; nothing changed. A kill that races the last leaf of the run can find it finished.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record WrongState(MachineDebugStatus Status) : MachineDebugCommandResult;

    /// <summary>The pause reached its orphan deadline at <paramref name="OrphanDeadline"/> before the <see cref="MachineDebugCommand.Step"/> or <see cref="MachineDebugCommand.Resume"/> came, so the run is abandoned at the next gate unless a deadline ends it first; nothing changed. <see cref="MachineDebugCommand.Kill"/> is still admitted.</summary>
    [Experimental("RWMACHINE001")]
    public sealed record Expired(DateTimeOffset OrphanDeadline) : MachineDebugCommandResult;
}

/// <summary>What a debugger is given.</summary>
[Experimental("RWMACHINE001")]
public sealed record MachineDebugOptions
{
    /// <summary>The shortest orphan timeout.</summary>
    public static readonly TimeSpan MinimumOrphanTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The longest orphan timeout.</summary>
    public static readonly TimeSpan MaximumOrphanTimeout = TimeSpan.FromSeconds(3600);

    private readonly TimeSpan orphanTimeout = TimeSpan.FromSeconds(300);

    /// <summary>How long a pause waits for a command before the run is abandoned: 300 seconds unless set.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 30 seconds or above 3600 seconds. 1.x clamps such a value; the machine refuses it.</exception>
    public TimeSpan OrphanTimeout
    {
        get => orphanTimeout;
        init => orphanTimeout = value < MinimumOrphanTimeout || value > MaximumOrphanTimeout
            ? throw new ArgumentOutOfRangeException(nameof(value), value, $"The orphan timeout is between {MinimumOrphanTimeout.TotalSeconds:0} and {MaximumOrphanTimeout.TotalSeconds:0} seconds.")
            : value;
    }
}
